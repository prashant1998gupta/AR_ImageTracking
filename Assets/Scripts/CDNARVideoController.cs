using UnityEngine;
using UnityEngine.Video;
using System.Runtime.InteropServices;

[RequireComponent(typeof(VideoPlayer))]
public class CDNARVideoController : MonoBehaviour
{
#if UNITY_WEBGL && !UNITY_EDITOR
    [DllImport("__Internal")] private static extern int GetWebGLSoundUnlockSerial();
    [DllImport("__Internal")] private static extern bool RequiresWebGLSoundUnlock();
    [DllImport("__Internal")] private static extern void SetWebGLCurrentTargetKey(string targetKey);
#endif

    [Tooltip("Optional: URL of the CDN-hosted .mp4 video. Can also be assigned directly in the VideoPlayer component.\n\n" +
             "videos/name.mp4 = a video made by the Super Editor (ARVideos folder); it is shipped with the build.")]
    public string cdnVideoUrl;

    public enum VideoFormat
    {
        /// <summary>Decide from the material: existing green-screen materials keep working, everything else is a normal video.</summary>
        Auto,
        Normal,
        /// <summary>Green or blue background that is removed while playing.</summary>
        GreenScreen,
        /// <summary>See-through video: colour on the left half, black-and-white mask on the right half.</summary>
        TransparentSideBySide,
        /// <summary>See-through video: colour in the top half, black-and-white mask in the bottom half.</summary>
        TransparentStacked,
    }

    [Tooltip("What kind of file this is. Auto = green screen if the material uses the chroma key shader, otherwise a normal video.\n\n" +
             "The two Transparent choices are colour + mask MP4s made by Tools > ARRISE > Super Editor. They play see-through on every " +
             "phone, which WebM with transparency does not.")]
    public VideoFormat videoFormat = VideoFormat.Auto;

    [Tooltip("Green screen only: how eagerly shadowed or uneven screen is removed. Lower it if parts of the subject turn see-through.")]
    [Range(0f, 1f)] public float screenRemoval = 0.5f;

    [Tooltip("Optional override for the sound prompt key used on WebGL/iOS. Leave empty to derive it from the parent target object.")]
    public string webGLSoundTargetKey;

    [Tooltip("If true, the video resumes from exactly where it got paused. If false, it simply restarts from 0.0s every time the image is scanned.")]
    public bool resumeVideoOnRetrack = true;

    [Tooltip("If true, the video will continuously loop. If false, it stops and waits for a re-track.")]
    public bool loopVideo = true;

    [Header("Keep Playing When Target Lost")]
    [Tooltip("OFF (default): the video pauses when the tracked image leaves the camera, as before.\n\n" +
             "ON: when the image is lost the video lifts off it and glides smoothly to the centre of the screen, " +
             "so the viewer can put the card down and keep watching. Scanning the image again glides it back on.")]
    public bool keepPlayingWhenTargetLost = false;

    [Tooltip("OFF (default): the video plays on the tracked image itself.\n\n" +
             "ON: as soon as the image is recognised the video plays in the centre of the screen, facing the " +
             "viewer, over the dimmed camera - it is never drawn on the image. It carries on when the image " +
             "leaves the camera (this implies Keep Playing When Target Lost).")]
    public bool showInScreenCentre = false;

    [Tooltip("How much of the video's edge fades out into the camera view. 0 = hard rectangle, 0.12 = soft, blended edge.")]
    [Range(0f, 0.3f)]
    public float softEdge = 0.12f;

    [Tooltip("Seconds the video takes to glide between the image and the centre of the screen.")]
    [Range(0.2f, 2f)]
    public float glideSeconds = 0.7f;

    [Tooltip("How much of the screen the centred video may fill. 1 = edge to edge.")]
    [Range(0.4f, 1f)]
    public float centreScreenFill = 0.92f;

    [Tooltip("Soft halo around the floating video, made from the video's own colours, so it seems to " +
             "light the space around it. 0 = off.")]
    [Range(0f, 1f)]
    public float ambientGlow = 0.75f;

    [Tooltip("Size of the halo, as a multiple of the video's size.")]
    [Range(1.2f, 4f)]
    public float glowSpread = 2.4f;

    [Tooltip("Where the floating video gets the phone's movement from.\n\n" +
             "Camera Image (default): worked out from the camera picture. No permission question on any phone. " +
             "Weaker in dark rooms or against plain walls.\n" +
             "Phone Sensor: the motion sensor. Precise, but iPhone needs the option below.\n" +
             "Off: the floating video stays fixed in the centre.")]
    public ARDetachedVideoView.MotionSource motionSource = ARDetachedVideoView.MotionSource.CameraImage;

    [Tooltip("How strongly the floating video reacts when the phone is moved. 0 = fixed to the screen. " +
             "1 = it hangs in the room: turn the phone and it slides away, then eases back to the centre.\n\n" +
             "0 also switches the motion effect off.")]
    [Range(0f, 1.5f)]
    public float followPhoneMotion = 1f;

    [Tooltip("Only used when Motion Source is Phone Sensor. iPhone only. iOS will not give a web page motion data until the viewer taps Allow on a system " +
             "dialog (\"... Would Like to Access Motion and Orientation\"). A page cannot skip it.\n\n" +
             "OFF (default): never show that dialog. On iPhone the floating video stays centred without " +
             "reacting to phone movement.\nON: show the dialog on the viewer's first tap, to get the motion effect.")]
    public bool askMotionPermissionOnIPhone = false;

    [Tooltip("How strongly the floating video reacts when the phone is slid sideways, up/down, or pushed " +
             "toward / pulled away from it (it comes closer or moves back). 0 = off.")]
    [Range(0f, 3f)]
    public float depthResponse = 1f;

    [Tooltip("Seconds the floating video takes to drift back to the centre after the phone is moved.")]
    [Range(0.1f, 2f)]
    public float recentreSeconds = 0.6f;

    [Tooltip("Seconds of glide put on every movement of the floating video, so it never steps or trembles. " +
             "Higher = silkier but lazier; lower = snappier but shows more hand shake.")]
    [Range(0f, 0.5f)]
    public float motionSmoothing = 0.16f;

    [Tooltip("Objects to keep hidden while the video is floating (the scan frame). Leave empty to " +
             "auto-find objects named 'ScanArea'.")]
    public GameObject[] hideWhileFloating;

    [Tooltip("Show a close (x) button on the full-screen view. Closing pauses the video and returns to scanning.")]
    public bool showCloseButton = true;

    [Tooltip("Optional artwork for the close button. Leave empty for the built-in frosted-glass button.")]
    public Sprite closeButtonSprite;

    [Tooltip("Colour behind the full-screen video. Opaque black hides the camera feed; lower the alpha to let it show through.")]
    public Color detachedBackdrop = new Color(0f, 0f, 0f, 0.6f);

    [Tooltip("Optional: A GameObject (like a loading spinner or UI text) to display while the video is buffering.")]
    public GameObject loadingIndicator;

    [Tooltip("Optional: A UI Panel or GameObject (buttons, descriptions) that should appear only when the video is visible.")]
    public GameObject overlayUI;

    [Header("Performance Settings")]
    [Tooltip("If true, the video shows immediately when tracked. This is faster but might cause a momentary white flash.")]
    public bool fastLoadMode = false;

    [Tooltip("How much video progress to wait for before showing. Higher = safer from white flash, Lower = faster appearance.")]
    public float antiFlickerThreshold = 2.0f;

    private VideoPlayer videoPlayer;
    private bool hasFinished = false;

    private Renderer videoRenderer;
    private Material floatingMaterial;                   // see-through video in the centre-screen view; null = plain video
    private Vector2 pictureShare = Vector2.one;          // part of the video file that is picture (half, next to a mask)
    private double lastRecordedTimeForCheck = -1;
    private int movingFrames = 0;
    private AudioSource targetAudioSource;
    private Coroutine pendingAudioRestoreCoroutine;
    private Coroutine pendingVisibilityRecoveryCoroutine;
    private VideoRenderMode configuredRenderMode;
    private Renderer configuredTargetRenderer;
    private string configuredTargetMaterialProperty;
    private RenderTexture configuredTargetTexture;
    private bool pendingSeekAfterPrepare;
    private double pendingSeekTime;
    private int visibilityRecoveryAttempts;

    // --- keep-playing-when-lost state ---
    private ARDetachedVideoView detachedView;
    private bool isDetached;
    private float returningSeconds;                      // how long the glide back has been running
    private bool returningFromDetached;                  // gliding back onto the image after a re-scan
    private int lastUnlockSerialAtPlay;
    private static CDNARVideoController detachedOwner;   // only one video may play detached at a time
    private static bool appQuitting;

    private const float VisibilityRecoveryDelaySeconds = 0.8f;
    private const int MaxVisibilityRecoveryAttemptsPerTrack = 1;

    private void Awake()
    {
        VideoPlayer originalVP = GetComponent<VideoPlayer>();
        if (string.IsNullOrEmpty(webGLSoundTargetKey))
        {
            webGLSoundTargetKey = ResolveWebGLSoundTargetKey();
        }

        videoRenderer = GetComponent<Renderer>();
        if (videoRenderer == null)
        {
            videoRenderer = GetComponentInChildren<Renderer>();
        }

        configuredRenderMode = originalVP.renderMode;
        configuredTargetRenderer = originalVP.targetMaterialRenderer != null ? originalVP.targetMaterialRenderer : videoRenderer;
        configuredTargetMaterialProperty = originalVP.targetMaterialProperty;
        configuredTargetTexture = originalVP.targetTexture;
        if (configuredTargetRenderer != null)
        {
            videoRenderer = configuredTargetRenderer;
        }
        
        SetUpSeeThroughVideo();

        // --- PERSISTENT PLAYER TRICK ---
        // By detaching the video player onto a permanent object, we keep the WebGL buffer fully alive
        // even when the AR image tracker disables this GameObject.
        GameObject persistentObj = new GameObject("PersistentVP_" + gameObject.name);
        DontDestroyOnLoad(persistentObj);
        
        videoPlayer = persistentObj.AddComponent<VideoPlayer>();
        
        // Clone essential properties
        if (!string.IsNullOrEmpty(cdnVideoUrl))
            videoPlayer.url = ResolveVideoUrl(cdnVideoUrl);
        else
            videoPlayer.url = originalVP.url;
            
        videoPlayer.source = originalVP.source;
        videoPlayer.clip = originalVP.clip;
        videoPlayer.playOnAwake = false;
        videoPlayer.isLooping = loopVideo;
        videoPlayer.renderMode = configuredRenderMode;
        
        videoPlayer.audioOutputMode = originalVP.audioOutputMode;
        if (originalVP.audioOutputMode == VideoAudioOutputMode.AudioSource)
        {
            targetAudioSource = originalVP.GetTargetAudioSource(0);
            videoPlayer.EnableAudioTrack(0, originalVP.IsAudioTrackEnabled(0));
            videoPlayer.SetTargetAudioSource(0, targetAudioSource);
        }

        RebindVideoOutputTargets();
        
        // Shut down the original one so it doesn't conflict
        originalVP.playOnAwake = false;
        originalVP.enabled = false;
        
        videoPlayer.loopPointReached += OnVideoEndReached;
        videoPlayer.prepareCompleted += OnPrepareCompleted;
        videoPlayer.errorReceived += OnVideoError; // Very important for WebGL debugging

        Application.quitting -= MarkQuitting;
        Application.quitting += MarkQuitting;

        if ((keepPlayingWhenTargetLost || showInScreenCentre) && followPhoneMotion > 0f
            && motionSource == ARDetachedVideoView.MotionSource.PhoneSensor)
        {
            ARDetachedVideoView.StartMotionFeed(askMotionPermissionOnIPhone);
        }

        // Auto-prepare in the background IMMEDIATELY when the scene loads!
        videoPlayer.Prepare();
    }

    /// <summary>"videos/name.mp4" lies next to the page in a build, and in the project's ARVideos folder while editing.</summary>
    private static string ResolveVideoUrl(string url)
    {
        if (string.IsNullOrEmpty(url) || url.Contains("://")) return url;
#if UNITY_EDITOR
        string project = System.IO.Path.GetDirectoryName(Application.dataPath);
        return "file://" + System.IO.Path.Combine(project, "ARVideos", System.IO.Path.GetFileName(url)).Replace('\\', '/');
#else
        string page = Application.absoluteURL;
        int end = page.IndexOfAny(new[] { '?', '#' });
        if (end >= 0) page = page.Substring(0, end);
        return page.Substring(0, page.LastIndexOf('/') + 1) + url;
#endif
    }

    /// <summary>
    /// Green screen and transparent videos: use the same background removal on the printed image and
    /// in the centre-screen view, with soft edges and the right transparency for the camera feed
    /// that lies behind the Unity canvas.
    /// </summary>
    private void SetUpSeeThroughVideo()
    {
        Material old = videoRenderer != null ? videoRenderer.sharedMaterial : null;
        string shaderName = old != null && old.shader != null ? old.shader.name : "";
        Color screen = old != null && old.HasProperty("_MaskCol") ? old.GetColor("_MaskCol") : Color.green;

        VideoFormat format = videoFormat;
        if (format == VideoFormat.Auto)
        {
            format = VideoFormat.Normal;
            if (shaderName == "Imagine/ChromaKeyCutout") format = VideoFormat.GreenScreen;
            else if (shaderName == "ARRISE/Video Card")
            {
                int saved = Mathf.RoundToInt(old.GetFloat("_Mode"));
                format = saved == 1 ? VideoFormat.GreenScreen : saved == 2 ? VideoFormat.TransparentSideBySide
                       : saved == 3 ? VideoFormat.TransparentStacked : VideoFormat.Normal;
            }
        }
        if (format == VideoFormat.Normal) return;

        Shader card = Resources.Load<Shader>("ARVideo/ARVideoCard"), ui = Resources.Load<Shader>("ARVideo/ARVideoUI");
        if (card == null || ui == null || !card.isSupported || !ui.isSupported)
        {
            Debug.LogError("[CDNARVideoController] The see-through video shaders are missing or not supported " +
                           "(Assets/Resources/ARVideo). The original material is used instead.");
            return;
        }

        bool packed = format != VideoFormat.GreenScreen;
        float mode = format == VideoFormat.GreenScreen ? 1f : format == VideoFormat.TransparentSideBySide ? 2f : 3f;
        pictureShare = format == VideoFormat.TransparentSideBySide ? new Vector2(0.5f, 1f)
                     : format == VideoFormat.TransparentStacked ? new Vector2(1f, 0.5f) : Vector2.one;

        floatingMaterial = new Material(ui) { name = "SeeThroughVideoFloating" };
        var onCard = new Material(card) { name = "SeeThroughVideo" };
        foreach (Material m in new[] { onCard, floatingMaterial })
        {
            m.SetFloat("_Mode", mode);
            m.SetColor("_MaskCol", screen);
            m.SetFloat("_AutoKey", 1f);
            m.SetFloat("_KeyStrength", screenRemoval);
        }

        if (videoRenderer == null) return;
        if (old != null && old.HasProperty("_MainTex"))
        {
            onCard.mainTextureScale = old.mainTextureScale;
            onCard.mainTextureOffset = old.mainTextureOffset;
            // A still first frame made for the old material has no mask in it. The texture the
            // player itself renders into always has to be carried over.
            if (!packed || configuredTargetTexture != null || shaderName == "ARRISE/Video Card") onCard.mainTexture = old.mainTexture;
        }
        videoRenderer.material = onCard;
        if (configuredRenderMode == VideoRenderMode.MaterialOverride) configuredTargetMaterialProperty = "_MainTex";
    }

    private void OnDestroy()
    {
        if (detachedOwner == this) detachedOwner = null;
        if (detachedView != null) detachedView.Hide(true);
        isDetached = false;
        returningFromDetached = false;

        if (videoPlayer != null)
        {
            videoPlayer.loopPointReached -= OnVideoEndReached;
            videoPlayer.prepareCompleted -= OnPrepareCompleted;
            videoPlayer.errorReceived -= OnVideoError;
        }

        if (pendingAudioRestoreCoroutine != null)
        {
            StopCoroutine(pendingAudioRestoreCoroutine);
            pendingAudioRestoreCoroutine = null;
        }

        if (pendingVisibilityRecoveryCoroutine != null)
        {
            StopCoroutine(pendingVisibilityRecoveryCoroutine);
            pendingVisibilityRecoveryCoroutine = null;
        }
    }

    private void OnVideoError(VideoPlayer source, string message)
    {
        Debug.LogError($"[CDNARVideoController] WebGL Video Error: {message}. Please check if the CDN allows CORS and if the video format is supported by the browser.");
    }

    private void Update()
    {
        // Gliding back onto the image: the floating view is still showing the video, so the real
        // plane stays hidden until it lands (OnReturnedToCard).
        if (returningFromDetached)
        {
            // Safety net: the glide must always finish. If the landing is never reported
            // (view destroyed, scene change, a missed frame), finish it here so the video
            // can never be left playing with its plane hidden.
            returningSeconds += Time.unscaledDeltaTime;
            if (returningSeconds > glideSeconds + 1.5f)
            {
                Debug.LogWarning("[CDNARVideoController] Return to card did not finish; forcing it.");
                if (detachedView != null) detachedView.Hide(true, false);
                OnReturnedToCard();
            }
            else
            {
                if (videoRenderer != null && videoRenderer.enabled) videoRenderer.enabled = false;
                return;
            }
        }

        // Centre mode: the video is never drawn on the card. Once it is really playing,
        // hand it to the centre-screen view.
        if (showInScreenCentre)
        {
            if (videoRenderer != null && videoRenderer.enabled) videoRenderer.enabled = false;
            if (!isDetached && videoPlayer != null && videoPlayer.isPrepared && videoPlayer.isPlaying && videoPlayer.time >= 0.15d)
            {
                BeginDetachedPlayback();
            }
            return;
        }

        // If Fast Load is on, we don't wait for frame counting
        if (fastLoadMode)
        {
            if (videoPlayer.isPrepared && !videoRenderer.enabled && IsVideoTextureReady())
            {
                videoRenderer.enabled = true;
                if (loadingIndicator != null) loadingIndicator.SetActive(false);
                if (overlayUI != null) overlayUI.SetActive(true);
            }
            return;
        }

        // Prevent white plane flash by hiding the renderer until the video starts pushing frames
        if (videoRenderer != null && !videoRenderer.enabled)
        {
            if (videoPlayer.isPrepared && videoPlayer.isPlaying)
            {
                if (lastRecordedTimeForCheck < 0)
                {
                    lastRecordedTimeForCheck = videoPlayer.time;
                }
                else
                {
                    // Check if time actually changed from the last frame. 
                    if (System.Math.Abs(videoPlayer.time - lastRecordedTimeForCheck) > 0.001)
                    {
                        movingFrames++;
                        lastRecordedTimeForCheck = videoPlayer.time;
                    }
                    
                    // Use the custom threshold from the inspector
                    // ALSO verify the video texture is actually on the material,
                    // otherwise the chroma key shader sees white and won't clip anything.
                    if (movingFrames >= antiFlickerThreshold && IsVideoTextureReady())
                    {
                        videoRenderer.enabled = true;
                        if (loadingIndicator != null) loadingIndicator.SetActive(false);
                        if (overlayUI != null) overlayUI.SetActive(true);
                    }
                }
            }
            else
            {
                movingFrames = 0;
                lastRecordedTimeForCheck = -1;
                if (loadingIndicator != null) loadingIndicator.SetActive(true);
            }
        }
    }

    /// <summary>
    /// Checks if the video texture has been written to the material.
    /// Without this, the chroma key shader may see the default white texture
    /// and fail to make the green screen transparent.
    /// </summary>
    private bool IsVideoTextureReady()
    {
        if (videoRenderer == null) return false;

        // For MaterialOverride mode, the VideoPlayer writes directly to _MainTex
        Material mat = videoRenderer.material;
        if (mat == null) return false;

        Texture tex = mat.mainTexture;
        // A valid video texture will be non-null and larger than the default placeholder (usually 4x4 or 8x8)
        if (tex != null && tex.width > 16 && tex.height > 16)
        {
            return true;
        }

        // For RenderTexture mode, check the videoPlayer's texture output directly
        if (videoPlayer.texture != null && videoPlayer.texture.width > 16)
        {
            return true;
        }

        return false;
    }

    private void OnEnable()
    {
        if (videoPlayer == null) return; // Happens momentarily before Awake completes

        // A different target's video may still be playing full-screen: stop it, this one takes over.
        if (detachedOwner != null && detachedOwner != this)
        {
            detachedOwner.EndDetachedPlayback(true);
        }

        // Our own video kept playing while the image was away: drop the full-screen view and
        // carry on from the current time, back on the card.
        // Centre mode and already on screen: the image was simply scanned again. Nothing to move.
        if (showInScreenCentre && isDetached)
        {
            if (!videoPlayer.isPlaying) PlayVideoWithWebGLAutoplayFallback();
            return;
        }

        bool resumingFromDetached = isDetached;
        if (resumingFromDetached)
        {
            // Glide back onto the image instead of snapping.
            isDetached = false;
            if (detachedView != null)
            {
                if (pendingAudioRestoreCoroutine != null)
                {
                    detachedView.StopCoroutine(pendingAudioRestoreCoroutine);
                    pendingAudioRestoreCoroutine = null;
                }
                returningFromDetached = true;
                returningSeconds = 0f;
                detachedView.ReturnToCard(videoRenderer, OnReturnedToCard);
            }
        }

        // Hide renderer instantly upon retrack to hide the white gap (only in stable mode)
        if (videoRenderer != null)
        {
            videoRenderer.enabled = fastLoadMode && !showInScreenCentre && !returningFromDetached; // If fast load is on, leave it enabled
        }
        
        if (loadingIndicator != null)
        {
            loadingIndicator.SetActive(!returningFromDetached); // Show loading spinner
        }

        if (overlayUI != null)
        {
            overlayUI.SetActive(false); // Hide overlay until video ready
        }

        movingFrames = 0;
        lastRecordedTimeForCheck = -1;
        visibilityRecoveryAttempts = 0;
        pendingSeekAfterPrepare = false;
        RebindVideoOutputTargets();

        if (!resumingFromDetached && (hasFinished || !resumeVideoOnRetrack))
        {
            hasFinished = false;
            videoPlayer.time = 0;
        }

        // Because the VideoPlayer is persistent in the background, its internal memory remembers exactly where it paused!
        // Calling Play() resumes INSTANTLY with ZERO network buffering required after the first time.
        PlayVideoWithWebGLAutoplayFallback();
    }

    private void OnPrepareCompleted(VideoPlayer vp)
    {
        RebindVideoOutputTargets();

        if (pendingSeekAfterPrepare)
        {
            vp.time = pendingSeekTime;
            pendingSeekAfterPrepare = false;
        }

        // If it finally finished background preparation and the AR image is currently being tracked, play!
        if (gameObject.activeInHierarchy)
        {
            PlayVideoWithWebGLAutoplayFallback();
        }
    }

    private void OnDisable()
    {
        if (ShouldKeepPlayingDetached())
        {
            BeginDetachedPlayback();
            return;
        }

        // Lost again while gliding back, and not allowed to keep playing: drop the floating view.
        if (returningFromDetached) EndDetachedPlayback(false);

        if (pendingAudioRestoreCoroutine != null)
        {
            StopCoroutine(pendingAudioRestoreCoroutine);
            pendingAudioRestoreCoroutine = null;
        }

        if (pendingVisibilityRecoveryCoroutine != null)
        {
            StopCoroutine(pendingVisibilityRecoveryCoroutine);
            pendingVisibilityRecoveryCoroutine = null;
        }

        ApplyWebGLAutoplayMute(false);

        if (loadingIndicator != null)
        {
            loadingIndicator.SetActive(false);
        }

        if (overlayUI != null)
        {
            overlayUI.SetActive(false);
        }

        if (videoPlayer != null && videoPlayer.isPlaying)
        {
            videoPlayer.Pause();
        }
    }

    private void OnVideoEndReached(VideoPlayer vp)
    {
        if (loopVideo) return; // Allow native looping to continue

        // 4. When the video reaches the end -> Reset properly.
        hasFinished = true;
        vp.Pause();
        vp.time = 0;

        // A non-looping video that finished while full-screen has nothing left to show.
        if (isDetached) EndDetachedPlayback(false);
    }

    // =====================================================================
    //  Keep playing when the target is lost
    // =====================================================================

    private static void MarkQuitting() { appQuitting = true; }

    /// <summary>True only for a genuine "image left the camera while the video was on screen".
    /// Scene unloads, app quit, and the tracker's start-up deactivation must still pause.</summary>
    private bool ShouldKeepPlayingDetached()
    {
        if (!(keepPlayingWhenTargetLost || showInScreenCentre) || appQuitting) return false;
        if (videoPlayer == null || !videoPlayer.isPrepared || !videoPlayer.isPlaying) return false;
        if (!gameObject.scene.isLoaded) return false;       // scene is being unloaded
        if (videoPlayer.time < 0.15d) return false;          // never really started (page-load deactivation)
        return true;
    }

    private void BeginDetachedPlayback()
    {
        // Coroutines die with this (now inactive) object - stop them cleanly, and hand the
        // iOS "restore sound after the user taps" wait over to the persistent view object.
        bool audioRestoreWasPending = pendingAudioRestoreCoroutine != null;
        if (pendingAudioRestoreCoroutine != null) { StopCoroutine(pendingAudioRestoreCoroutine); pendingAudioRestoreCoroutine = null; }
        if (pendingVisibilityRecoveryCoroutine != null) { StopCoroutine(pendingVisibilityRecoveryCoroutine); pendingVisibilityRecoveryCoroutine = null; }

        if (loadingIndicator != null) loadingIndicator.SetActive(false);
        if (overlayUI != null) overlayUI.SetActive(false);

        if (detachedOwner != null && detachedOwner != this) detachedOwner.EndDetachedPlayback(true);

        if (detachedView == null)
        {
            detachedView = videoPlayer.gameObject.AddComponent<ARDetachedVideoView>();
            detachedView.Build(videoPlayer, new ARDetachedVideoView.Options
            {
                showCloseButton = showCloseButton,
                backdrop = detachedBackdrop,
                // a see-through video has its own outline: no frame to soften, no box to glow
                softEdge = floatingMaterial != null ? 0f : softEdge,
                videoMaterial = floatingMaterial,
                pictureShare = pictureShare,
                glideSeconds = glideSeconds,
                screenFill = centreScreenFill,
                motionSource = motionSource,
                motionFollow = motionSource == ARDetachedVideoView.MotionSource.Off ? 0f : followPhoneMotion,
                recentreSeconds = recentreSeconds,
                motionSmoothing = motionSmoothing,
                closeSprite = closeButtonSprite,
                depthResponse = followPhoneMotion > 0f ? depthResponse : 0f,
                hideWhileFloating = ResolveHideWhileFloating(),
                glowStrength = floatingMaterial != null ? 0f : ambientGlow,
                glowSpread = glowSpread,
            }, () => EndDetachedPlayback(true));
        }

        isDetached = true;
        returningFromDetached = false;
        detachedOwner = this;
        // Start from where the video is on the image right now, then hide the real plane so
        // only the gliding copy is visible.
        detachedView.FlyToCentre(videoRenderer);
        if (videoRenderer != null) videoRenderer.enabled = false;

        if (audioRestoreWasPending)
        {
            pendingAudioRestoreCoroutine = detachedView.StartCoroutine(RestoreAudioAfterPlaybackStarts(lastUnlockSerialAtPlay));
        }
    }

    private GameObject[] ResolveHideWhileFloating()
    {
        if (hideWhileFloating != null && hideWhileFloating.Length > 0) return hideWhileFloating;

        // Scenes made by the AR Setup wizard call the scan frame "ScanArea". It is inactive while
        // the image is tracked, so the search has to include inactive objects.
        var found = new System.Collections.Generic.List<GameObject>();
        foreach (var tr in Resources.FindObjectsOfTypeAll<Transform>())
        {
            if (tr.name == "ScanArea" && tr.gameObject.scene.IsValid() && tr.gameObject.scene == gameObject.scene)
            {
                found.Add(tr.gameObject);
            }
        }
        return found.ToArray();
    }

    /// <summary>The floating copy has landed back on the image: show the real video plane in the
    /// same frame so there is no gap.</summary>
    private void OnReturnedToCard()
    {
        returningFromDetached = false;
        if (detachedOwner == this) detachedOwner = null;
        if (!isActiveAndEnabled || videoRenderer == null || videoPlayer == null) return;

        if (videoPlayer.isPlaying)
        {
            videoRenderer.enabled = true;
            if (loadingIndicator != null) loadingIndicator.SetActive(false);
            if (overlayUI != null) overlayUI.SetActive(true);
        }
    }

    /// <summary>Leave the full-screen view. pauseVideo = true when the viewer closed it or another
    /// target took over; false when this target was scanned again and playback simply continues.</summary>
    public void EndDetachedPlayback(bool pauseVideo)
    {
        if (detachedOwner == this) detachedOwner = null;
        if (!isDetached && !returningFromDetached) return;
        isDetached = false;
        returningFromDetached = false;

        if (detachedView != null)
        {
            if (pendingAudioRestoreCoroutine != null)
            {
                detachedView.StopCoroutine(pendingAudioRestoreCoroutine);
                pendingAudioRestoreCoroutine = null;
            }
            // If the image is not in view the viewer has to scan again, so the scan frame returns.
            detachedView.Hide(false, !isActiveAndEnabled);
        }

        if (pauseVideo && videoPlayer != null)
        {
            ApplyWebGLAutoplayMute(false);
            if (videoPlayer.isPlaying) videoPlayer.Pause();
        }
    }

    private void PlayVideoWithWebGLAutoplayFallback()
    {
        RebindVideoOutputTargets();

#if UNITY_WEBGL && !UNITY_EDITOR
        SetWebGLCurrentTargetKey(webGLSoundTargetKey);

        if (RequiresWebGLSoundUnlock())
        {
            int unlockSerialAtPlay = GetWebGLSoundUnlockSerial();
            lastUnlockSerialAtPlay = unlockSerialAtPlay;
            ApplyWebGLAutoplayMute(true);

            if (pendingAudioRestoreCoroutine != null)
            {
                StopCoroutine(pendingAudioRestoreCoroutine);
            }

            videoPlayer.Play();
            pendingAudioRestoreCoroutine = StartCoroutine(RestoreAudioAfterPlaybackStarts(unlockSerialAtPlay));
            StartVisibilityRecoveryWatch();
            return;
        }
#endif

        videoPlayer.Play();
        StartVisibilityRecoveryWatch();
    }

    private string ResolveWebGLSoundTargetKey()
    {
        if (transform.parent != null)
        {
            return transform.parent.name;
        }

        return gameObject.name;
    }

    private void OnWebGLTargetTrackingStateChanged(string targetId)
    {
        if (!string.IsNullOrEmpty(targetId))
        {
            webGLSoundTargetKey = targetId;
        }
    }

    private void RebindVideoOutputTargets()
    {
        if (videoPlayer == null)
        {
            return;
        }

        if (configuredRenderMode == VideoRenderMode.MaterialOverride)
        {
            if (configuredTargetRenderer == null)
            {
                configuredTargetRenderer = videoRenderer != null ? videoRenderer : GetComponent<Renderer>();
                if (configuredTargetRenderer == null)
                {
                    configuredTargetRenderer = GetComponentInChildren<Renderer>();
                }
            }

            if (configuredTargetRenderer != null)
            {
                videoPlayer.targetMaterialRenderer = configuredTargetRenderer;
                videoRenderer = configuredTargetRenderer;
            }

            videoPlayer.targetMaterialProperty = configuredTargetMaterialProperty;
            return;
        }

        if (configuredRenderMode == VideoRenderMode.RenderTexture)
        {
            videoPlayer.targetTexture = configuredTargetTexture;
        }
    }

    private void StartVisibilityRecoveryWatch()
    {
        if (showInScreenCentre || returningFromDetached) return;   // the card renderer is hidden on purpose

        if (pendingVisibilityRecoveryCoroutine != null)
        {
            StopCoroutine(pendingVisibilityRecoveryCoroutine);
        }

        pendingVisibilityRecoveryCoroutine = StartCoroutine(RecoverInvisiblePlaybackIfNeeded());
    }

    private System.Collections.IEnumerator RecoverInvisiblePlaybackIfNeeded()
    {
        while (videoPlayer != null && !videoPlayer.isPlaying)
        {
            yield return null;
        }

        float elapsed = 0f;
        while (videoPlayer != null && videoPlayer.isPlaying && elapsed < VisibilityRecoveryDelaySeconds)
        {
            if (videoRenderer == null || videoRenderer.enabled || IsVideoTextureReady())
            {
                pendingVisibilityRecoveryCoroutine = null;
                yield break;
            }

            elapsed += Time.unscaledDeltaTime;
            yield return null;
        }

        if (videoPlayer == null || !videoPlayer.isPlaying || videoRenderer == null || videoRenderer.enabled || IsVideoTextureReady())
        {
            pendingVisibilityRecoveryCoroutine = null;
            yield break;
        }

        if (visibilityRecoveryAttempts >= MaxVisibilityRecoveryAttemptsPerTrack)
        {
            Debug.LogWarning($"[CDNARVideoController] Playback stayed audio-only for '{name}' after retrack. Recovery limit reached.");
            pendingVisibilityRecoveryCoroutine = null;
            yield break;
        }

        visibilityRecoveryAttempts++;
        pendingSeekTime = resumeVideoOnRetrack ? videoPlayer.time : 0d;
        pendingSeekAfterPrepare = resumeVideoOnRetrack && pendingSeekTime > 0.05d;

        Debug.LogWarning($"[CDNARVideoController] Recovering invisible playback for '{name}' at {pendingSeekTime:0.00}s.");

        RebindVideoOutputTargets();
        videoPlayer.Pause();
        videoPlayer.Prepare();
        pendingVisibilityRecoveryCoroutine = null;
    }

    private System.Collections.IEnumerator RestoreAudioAfterPlaybackStarts(int unlockSerialAtPlay)
    {
        while (videoPlayer != null && !videoPlayer.isPlaying)
        {
            yield return null;
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        while (videoPlayer != null && videoPlayer.isPlaying && GetWebGLSoundUnlockSerial() == unlockSerialAtPlay)
        {
            yield return null;
        }
#endif

        if (videoPlayer != null && videoPlayer.isPlaying)
        {
            ApplyWebGLAutoplayMute(false);
        }

        pendingAudioRestoreCoroutine = null;
    }

    private void ApplyWebGLAutoplayMute(bool muted)
    {
#if UNITY_WEBGL && !UNITY_EDITOR
        if (videoPlayer == null)
        {
            return;
        }

        if (videoPlayer.audioOutputMode == VideoAudioOutputMode.AudioSource)
        {
            if (targetAudioSource != null)
            {
                targetAudioSource.mute = muted;
            }

            return;
        }

        if (videoPlayer.audioOutputMode == VideoAudioOutputMode.Direct)
        {
            videoPlayer.SetDirectAudioMute(0, muted);
        }
#endif
    }
}
