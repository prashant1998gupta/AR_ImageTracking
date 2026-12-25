using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace Arrise.SuperEditor
{
    /// <summary>
    /// Drop a picture and a video, press Create. Works out what the video is, converts it for every
    /// phone, lines it up with the print, and makes the web page and / or the Unity scene.
    /// </summary>
    public class SuperEditorWindow : EditorWindow
    {
        static readonly string[] Pictures = { ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".tif", ".tiff" };
        static readonly string[] Videos = { ".mp4", ".mov", ".webm", ".m4v", ".mkv", ".avi", ".gif" };
        static readonly string[] KindNames = { "Automatic", "Normal video", "Green screen", "Blue screen", "Transparent", "Colour + mask, side by side", "Colour + mask, stacked" };

        [SerializeField] SuperCampaign campaign = new SuperCampaign();
        [SerializeField] bool showLook, showPlay;
        Vector2 scroll;

        // work in the background
        Task job; CancellationTokenSource stop; volatile string step = ""; volatile float amount;
        List<SuperBuilder.Ready> media; long pageBytes; double started;
        string failure, doneText; bool pageMade, sceneMade;
        bool toolsReady; double toolsChecked = -100;
        readonly Queue<Action> later = new Queue<Action>();     // results handed back to the main thread
        readonly SemaphoreSlim oneLook = new SemaphoreSlim(2);

        GUIStyle title, box, drop, small, good, warn, bad, big;

        [MenuItem("Tools/ARRISE/Super Editor", priority = 0)]
        public static void Open()
        {
            var w = GetWindow<SuperEditorWindow>("Super Editor");
            w.minSize = new Vector2(440, 560);
        }

        void OnEnable()
        {
            EditorApplication.update += Tick;
            ARMedia.ToolFolder = EditorPrefs.GetString("ARRISE.ffmpegFolder", "");
            foreach (SuperTarget t in campaign.targets) Look(t);       // reopen after a script reload
        }
        void OnDisable()
        {
            EditorApplication.update -= Tick;
            stop?.Cancel();
            foreach (SuperTarget t in campaign.targets) DropThumbs(t);
        }
        static void DropThumbs(SuperTarget t)
        {
            if (t.posterThumb != null) DestroyImmediate(t.posterThumb);
            if (t.videoThumb != null) DestroyImmediate(t.videoThumb);
        }

        void Tick()
        {
            bool any = false;
            while (true)
            {
                Action a; lock (later) { if (later.Count == 0) break; a = later.Dequeue(); }
                a(); any = true;
            }
            if (any || job != null || campaign.targets.Any(t => t.looking)) Repaint();
        }
        void Back(Action a) { lock (later) later.Enqueue(a); }

        // ------------------------------------------------------------------ files

        static bool Is(string path, string[] kinds) => kinds.Contains(Path.GetExtension(path).ToLowerInvariant());

        /// <summary>Any number of pictures and videos at once; each video goes to the picture with the most similar name.</summary>
        public void AddFiles(IEnumerable<string> paths)
        {
            var files = paths.SelectMany(p => Directory.Exists(p) ? Directory.GetFiles(p) : new[] { p }).Select(Path.GetFullPath).ToList();
            foreach (string f in files.Where(f => Is(f, Pictures)))
            {
                SuperTarget t = campaign.targets.FirstOrDefault(x => string.IsNullOrEmpty(x.posterPath));
                if (t == null) campaign.targets.Add(t = new SuperTarget());
                t.posterPath = f; if (string.IsNullOrEmpty(t.id)) t.id = SuperCampaign.Slugify(Path.GetFileNameWithoutExtension(f), "Target");
                Look(t);
            }
            foreach (string f in files.Where(f => Is(f, Videos)))
            {
                SuperTarget t = campaign.targets.Where(x => string.IsNullOrEmpty(x.videoPath)).OrderByDescending(x => Likeness(x.posterPath, f)).FirstOrDefault();
                if (t == null) campaign.targets.Add(t = new SuperTarget());
                SetVideo(t, f);
            }
            if (string.IsNullOrWhiteSpace(campaign.name) && campaign.targets.Count > 0)
            {
                string from = campaign.targets[0].posterPath; if (string.IsNullOrEmpty(from)) from = campaign.targets[0].videoPath;
                campaign.name = SuperCampaign.Slugify(Path.GetFileNameWithoutExtension(from), "").Replace('_', ' ');
            }
            campaign.FixIds(); doneText = null; failure = null; Repaint();
        }
        static int Likeness(string a, string b)
        {
            Func<string, IEnumerable<string>> words = s => System.Text.RegularExpressions.Regex.Matches(Path.GetFileNameWithoutExtension(s ?? "").ToLowerInvariant(), "[a-z]{3,}|[0-9]+").Cast<System.Text.RegularExpressions.Match>().Select(m => m.Value);
            return words(a).Intersect(words(b)).Sum(w => w.Length);
        }
        void SetVideo(SuperTarget t, string f) { t.videoPath = f; t.kindOverride = -1; t.info = null; Look(t); }

        // Thumbnails, kind of video and quality of the picture, found in the background.
        void Look(SuperTarget t)
        {
            t.problem = null; t.looking = true;
            string poster = t.posterPath, video = t.videoPath, dir = Path.GetFullPath("Temp/SuperEditor"), tag = Guid.NewGuid().ToString("N");
            bool needScore = t.score == null || t.posterThumb == null, needInfo = t.info == null || t.videoThumb == null;
            Task.Run(() =>
            {
                string error = null, pic = null, vid = null; VideoInfo info = null; ARMedia.TargetScore score = null;
                oneLook.Wait();
                try
                {
                    if (!string.IsNullOrEmpty(poster) && needScore) { ARMedia.SaveJpeg(poster, pic = dir + "/p" + tag + ".jpg", 360); score = ARMedia.ScoreTarget(poster); }
                    if (!string.IsNullOrEmpty(video) && needInfo)
                    {
                        info = ARMedia.Analyse(video);
                        ARMedia.SaveJpeg(SaveStill(video, info, dir + "/f" + tag + ".png"), vid = dir + "/v" + tag + ".jpg", 360);
                    }
                }
                catch (Exception e) { error = e.Message; }
                finally { oneLook.Release(); }
                Back(() =>
                {
                    if (t.posterPath != poster || t.videoPath != video) return;     // changed meanwhile: a newer look is running
                    t.looking = false; t.problem = error;
                    if (score != null) t.score = score;
                    if (info != null) t.info = info;
                    if (pic != null && File.Exists(pic)) { if (t.posterThumb != null) DestroyImmediate(t.posterThumb); t.posterThumb = Load(pic); }
                    if (vid != null && File.Exists(vid)) { if (t.videoThumb != null) DestroyImmediate(t.videoThumb); t.videoThumb = Load(vid); }
                });
            });
        }
        static string SaveStill(string video, VideoInfo info, string to) { Directory.CreateDirectory(Path.GetDirectoryName(to)); ARMedia.SaveFrame(video, to, info.duration * 0.35, 360); return to; }
        static Texture2D Load(string file) { var x = new Texture2D(2, 2) { hideFlags = HideFlags.HideAndDontSave }; x.LoadImage(File.ReadAllBytes(file)); return x; }

        // ------------------------------------------------------------------ create

        void Create()
        {
            campaign.FixIds();
            string scene = SuperBuilder.ScenePath(campaign);
            if (campaign.makeScene)
            {
                if (EditorApplication.isPlayingOrWillChangePlaymode) { failure = "Leave Play mode first."; return; }
                if (File.Exists(scene) && !EditorUtility.DisplayDialog("Replace the scene?", scene + " already exists. Creating it again replaces it, including changes made to it by hand.\n\nUse another campaign name to keep both.", "Replace it", "Cancel")) return;
                if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            }
            failure = doneText = null; pageMade = sceneMade = false; media = null; pageBytes = 0; started = EditorApplication.timeSinceStartup;
            SuperBuilder.Save(campaign);
            // a snapshot: the window stays usable while this runs
            var c = JsonUtility.FromJson<SuperCampaign>(JsonUtility.ToJson(campaign));
            for (int i = 0; i < c.targets.Count; i++) c.targets[i].info = campaign.targets[i].info;
            SuperBuilder.Paths paths = SuperBuilder.GetPaths(c);
            stop = new CancellationTokenSource(); CancellationToken token = stop.Token;
            EditorApplication.LockReloadAssemblies();
            job = Task.Run(() =>
            {
                media = SuperBuilder.PrepareMedia(c, paths, (s, f) => { step = s; amount = f * 0.92f; }, token);
                if (c.makePage) { step = "Making the web page"; amount = 0.94f; pageBytes = SuperBuilder.BuildPage(c, paths, media); }
            });
            job.ContinueWith(t => Back(() => Finish(c, t)));
        }

        void Finish(SuperCampaign c, Task t)
        {
            job = null; EditorApplication.UnlockReloadAssemblies();
            Exception e = t.Exception != null ? t.Exception.GetBaseException() : null;
            if (t.IsCanceled || e is OperationCanceledException) { failure = "Stopped. Nothing was replaced."; return; }
            if (e != null) { failure = e.Message; Debug.LogException(e); return; }
            pageMade = c.makePage;
            if (c.makeScene)
            {
                try { EditorUtility.DisplayProgressBar("Super Editor", "Making the Unity scene", 0.97f); SuperBuilder.BuildScene(c, media); sceneMade = true; }
                catch (Exception x) { failure = "The Unity scene could not be made: " + x.Message; Debug.LogException(x); }
                finally { EditorUtility.ClearProgressBar(); }
            }
            var lines = media.Select(r => r.target.id + ": " + r.video.width + " x " + r.video.height + ", " + Size(r.video.bytes) + (r.video.mode == "packed" ? ", see-through" : "") +
                                          (r.place.matched ? ", lined up with the picture" : ", centred on the picture"));
            doneText = string.Join("\n", lines) + (pageMade ? "\nWhole page: " + Size(pageBytes) : "") + "\nTook " + (EditorApplication.timeSinceStartup - started).ToString("0") + " s";
        }
        static string Size(long b) => b > 1000000 ? (b / 1048576f).ToString("0.0") + " MB" : (b / 1024f).ToString("0") + " KB";

        // ------------------------------------------------------------------ window

        void Styles()
        {
            if (title != null) return;
            title = new GUIStyle(EditorStyles.boldLabel) { fontSize = 18 };
            box = new GUIStyle(EditorStyles.helpBox) { padding = new RectOffset(12, 12, 10, 12), margin = new RectOffset(4, 4, 4, 6) };
            drop = new GUIStyle(EditorStyles.helpBox) { alignment = TextAnchor.MiddleCenter, fontSize = 14, fontStyle = FontStyle.Bold };
            small = new GUIStyle(EditorStyles.wordWrappedMiniLabel) { fontSize = 11 };
            good = new GUIStyle(small) { normal = { textColor = EditorGUIUtility.isProSkin ? new Color(.45f, .9f, .5f) : new Color(.05f, .45f, .1f) } };
            warn = new GUIStyle(small) { normal = { textColor = EditorGUIUtility.isProSkin ? new Color(1f, .78f, .35f) : new Color(.55f, .33f, 0f) } };
            bad = new GUIStyle(small) { normal = { textColor = EditorGUIUtility.isProSkin ? new Color(1f, .5f, .45f) : new Color(.7f, .05f, .05f) } };
            big = new GUIStyle(GUI.skin.button) { fontSize = 15, fontStyle = FontStyle.Bold, fixedHeight = 42 };
        }

        void OnGUI()
        {
            Styles();
            if (EditorApplication.timeSinceStartup - toolsChecked > 3 && !toolsReady) { toolsReady = ARMedia.ToolsReady; toolsChecked = EditorApplication.timeSinceStartup; }
            TakeDrops();
            scroll = EditorGUILayout.BeginScrollView(scroll);
            EditorGUILayout.Space(6);
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Label("Super Editor", title); GUILayout.FlexibleSpace();
                using (new EditorGUI.DisabledScope(job != null))
                {
                    if (GUILayout.Button("New", GUILayout.Width(50)) && (campaign.targets.Count == 0 || EditorUtility.DisplayDialog("Start again?", "Clear this window? Finished pages and scenes stay.", "Clear", "Cancel"))) { foreach (var t in campaign.targets) DropThumbs(t); campaign = new SuperCampaign(); doneText = failure = null; }
                    if (GUILayout.Button("Open earlier", GUILayout.Width(95))) OpenMenu();
                }
            }
            if (!toolsReady) { NoTools(); EditorGUILayout.EndScrollView(); return; }

            using (new EditorGUI.DisabledScope(job != null))
            {
                Rect r = GUILayoutUtility.GetRect(10, campaign.targets.Count == 0 ? 130 : 54, GUILayout.ExpandWidth(true));
                if (GUI.Button(r, campaign.targets.Count == 0 ? "Drop the printed picture and its video here\n\nor click to choose files" : "Drop more pictures and videos here, or click to choose", drop)) Choose();
                for (int i = 0; i < campaign.targets.Count; i++) if (!TargetBox(campaign.targets[i], i)) { DropThumbs(campaign.targets[i]); campaign.targets.RemoveAt(i--); }
                if (campaign.targets.Count > 0) Settings();
            }
            if (campaign.targets.Count > 0) CreateBox();
            EditorGUILayout.EndScrollView();
        }

        void TakeDrops()
        {
            Event e = Event.current;
            if ((e.type != EventType.DragUpdated && e.type != EventType.DragPerform) || job != null || !toolsReady) return;
            var files = DragAndDrop.paths.Where(p => Directory.Exists(p) || Is(p, Pictures) || Is(p, Videos)).ToList();
            if (files.Count == 0) return;
            DragAndDrop.visualMode = DragAndDropVisualMode.Copy;
            if (e.type == EventType.DragPerform) { DragAndDrop.AcceptDrag(); AddFiles(files); }
            e.Use();
        }
        void Choose()
        {
            string f = EditorUtility.OpenFilePanelWithFilters("Choose a picture or a video", "", new[] { "Pictures and videos", string.Join(",", Pictures.Concat(Videos).Select(x => x.Substring(1))), "All files", "*" });
            if (!string.IsNullOrEmpty(f)) AddFiles(new[] { f });
            GUIUtility.ExitGUI();
        }
        void OpenMenu()
        {
            var m = new GenericMenu();
            string[] all = Directory.Exists(SuperBuilder.VideoFolder) ? Directory.GetFiles(SuperBuilder.VideoFolder, "*.campaign.json") : new string[0];
            if (all.Length == 0) m.AddDisabledItem(new GUIContent("Nothing made yet"));
            foreach (string f in all.OrderByDescending(File.GetLastWriteTime))
                m.AddItem(new GUIContent(Path.GetFileName(f).Replace(".campaign.json", "")), false, () =>
                {
                    foreach (var t in campaign.targets) DropThumbs(t);
                    campaign = JsonUtility.FromJson<SuperCampaign>(File.ReadAllText(f)); doneText = failure = null;
                    foreach (var t in campaign.targets) Look(t);
                });
            m.ShowAsContext();
        }

        void NoTools()
        {
            using (new EditorGUILayout.VerticalScope(box))
            {
                GUILayout.Label("One free tool is needed: ffmpeg", EditorStyles.boldLabel);
                GUILayout.Label("It reads and writes the videos. Install it once with this command in a terminal, then restart Unity Hub and Unity:", small);
                EditorGUILayout.SelectableLabel(Application.platform == RuntimePlatform.OSXEditor ? "brew install ffmpeg" : "winget install Gyan.FFmpeg", EditorStyles.textField, GUILayout.Height(20));
                if (GUILayout.Button("It is already installed: choose its folder"))
                {
                    string f = EditorUtility.OpenFolderPanel("Folder with ffmpeg and ffprobe", "", "");
                    if (!string.IsNullOrEmpty(f)) { ARMedia.ToolFolder = f; EditorPrefs.SetString("ARRISE.ffmpegFolder", f); toolsChecked = -100; }
                    GUIUtility.ExitGUI();
                }
            }
        }

        // returns false when the target was removed
        bool TargetBox(SuperTarget t, int index)
        {
            bool keep = true;
            using (new EditorGUILayout.VerticalScope(box))
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    t.id = EditorGUILayout.TextField(t.id, EditorStyles.boldLabel);
                    if (GUILayout.Button("Remove", EditorStyles.miniButton, GUILayout.Width(62))) keep = false;
                }
                using (new EditorGUILayout.HorizontalScope())
                {
                    Slot(t, true); GUILayout.Space(10); Slot(t, false); GUILayout.FlexibleSpace();
                }
                if (t.looking) GUILayout.Label("Looking at the files...", small);
                if (!string.IsNullOrEmpty(t.problem)) GUILayout.Label(t.problem, bad);

                if (t.score != null)
                    GUILayout.Label("Tracking " + t.score.stars.ToString("0.#") + " / 5. " + t.score.advice, t.score.stars >= 4 ? good : t.score.stars >= 2.5f ? warn : bad);
                if (t.info != null)
                {
                    GUILayout.Label("Video: " + KindNames[(int)t.info.kind + 1].ToLowerInvariant() + ", " + t.info.width + " x " + t.info.height + ", " + t.info.duration.ToString("0.#") + " s, " + Size(t.info.bytes) + (t.info.hasAudio ? "" : ", no sound"), good);
                    if (t.info.warnings.Count > 0) GUILayout.Label("Will be fixed: " + string.Join(" ", t.info.warnings), small);
                }

                t.kindOverride = EditorGUILayout.Popup("Background", t.kindOverride + 1, KindNames) - 1;
                int kind = t.kindOverride >= 0 ? t.kindOverride : t.info != null ? (int)t.info.kind : 0;
                if (kind == (int)VideoKind.GreenScreen || kind == (int)VideoKind.BlueScreen)
                    t.keyStrength = EditorGUILayout.Slider(new GUIContent("Screen removal", "Higher removes shadows on the screen. Lower it if parts of the subject turn see-through."), t.keyStrength, 0, 1);
                t.autoPlace = EditorGUILayout.Toggle(new GUIContent("Place it automatically", "Lines the video up with the same artwork on the print, or centres it."), t.autoPlace);
                if (!t.autoPlace)
                    using (new EditorGUI.IndentLevelScope())
                    {
                        t.width = Mathf.Max(0.05f, EditorGUILayout.FloatField(new GUIContent("Width", "1 = as wide as the picture"), t.width));
                        t.x = EditorGUILayout.Slider(new GUIContent("Right / left", "in picture widths, 0 = middle"), t.x, -1.5f, 1.5f);
                        t.y = EditorGUILayout.Slider(new GUIContent("Up / down", "in picture widths, 0 = middle"), t.y, -1.5f, 1.5f);
                        t.pop = EditorGUILayout.Slider(new GUIContent("Stands out", "0 = flat on the paper"), t.pop, 0, 0.4f);
                    }
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.PrefixLabel(new GUIContent("Button (optional)", "Web page only: text and link, for example Shop now"));
                    t.buttonLabel = EditorGUILayout.TextField(t.buttonLabel, GUILayout.Width(110)); t.buttonUrl = EditorGUILayout.TextField(t.buttonUrl);
                }
            }
            return keep;
        }

        void Slot(SuperTarget t, bool poster)
        {
            Texture2D x = poster ? t.posterThumb : t.videoThumb; string path = poster ? t.posterPath : t.videoPath;
            using (new EditorGUILayout.VerticalScope(GUILayout.Width(150)))
            {
                Rect r = GUILayoutUtility.GetRect(150, 130, GUILayout.Width(150));
                if (GUI.Button(r, x == null ? (string.IsNullOrEmpty(path) ? (poster ? "Drop the picture" : "Drop the video") : "") : "", EditorStyles.helpBox))
                {
                    string f = EditorUtility.OpenFilePanel(poster ? "Printed picture" : "Video", string.IsNullOrEmpty(path) ? "" : Path.GetDirectoryName(path), string.Join(",", (poster ? Pictures : Videos).Select(k => k.Substring(1))));
                    if (!string.IsNullOrEmpty(f)) { if (poster) { t.posterPath = Path.GetFullPath(f); t.score = null; Look(t); } else SetVideo(t, Path.GetFullPath(f)); }
                    GUIUtility.ExitGUI();
                }
                if (x != null) GUI.DrawTexture(new Rect(r.x + 4, r.y + 4, r.width - 8, r.height - 8), x, ScaleMode.ScaleToFit);
                GUILayout.Label(string.IsNullOrEmpty(path) ? " " : Path.GetFileName(path), EditorStyles.miniLabel, GUILayout.Width(150));
            }
        }

        void Settings()
        {
            SuperCampaign c = campaign;
            using (new EditorGUILayout.VerticalScope(box))
            {
                c.name = EditorGUILayout.TextField("Campaign name", c.name);
                c.playInCentre = EditorGUILayout.Popup("Video plays", c.playInCentre ? 1 : 0, new[] { "On the picture", "In the middle of the screen" }) == 1;
                if (!c.playInCentre) c.keepPlaying = EditorGUILayout.Toggle(new GUIContent("Keep playing when lost", "The video lifts off and carries on in the middle of the screen."), c.keepPlaying);
                c.quality = (VideoQuality)EditorGUILayout.EnumPopup(new GUIContent("Video quality", "Light = smallest download, Crisp = sharpest"), c.quality);
                c.analyticsKey = EditorGUILayout.TextField(new GUIContent("Analytics key", "From the dashboard. Empty = no tracking."), c.analyticsKey);

                showPlay = EditorGUILayout.Foldout(showPlay, "More playback options", true);
                if (showPlay)
                    using (new EditorGUI.IndentLevelScope())
                    {
                        c.loop = EditorGUILayout.Toggle("Repeat the video", c.loop); c.sound = EditorGUILayout.Toggle("Sound", c.sound); c.closeButton = EditorGUILayout.Toggle("Close button", c.closeButton);
                    }
                showLook = EditorGUILayout.Foldout(showLook, "Start screen of the web page", true);
                if (showLook)
                    using (new EditorGUI.IndentLevelScope())
                    {
                        c.headline = EditorGUILayout.TextField("Headline", c.headline); c.intro = EditorGUILayout.TextField("Text", c.intro);
                        using (new EditorGUILayout.HorizontalScope()) { EditorGUILayout.PrefixLabel("Logo text"); int was = EditorGUI.indentLevel; EditorGUI.indentLevel = 0; c.brandBox = EditorGUILayout.TextField(c.brandBox); c.brandText = EditorGUILayout.TextField(c.brandText); EditorGUI.indentLevel = was; }
                        Color col; if (!ColorUtility.TryParseHtmlString(c.accent, out col)) col = new Color(.9f, .04f, .08f);
                        c.accent = "#" + ColorUtility.ToHtmlStringRGB(EditorGUILayout.ColorField(new GUIContent("Colour"), col, true, false, false));
                    }
                EditorGUILayout.Space(4);
                c.makePage = EditorGUILayout.ToggleLeft("Make the light web page (no Unity build needed)", c.makePage);
                c.makeScene = EditorGUILayout.ToggleLeft("Make a Unity scene", c.makeScene);
                if (c.makeScene) using (new EditorGUI.IndentLevelScope()) c.buildSceneNext = EditorGUILayout.ToggleLeft("Make it the scene that gets built (unticks the others in Build Settings)", c.buildSceneNext);
            }
        }

        void CreateBox()
        {
            if (job != null)
            {
                EditorGUI.ProgressBar(GUILayoutUtility.GetRect(10, 26, GUILayout.ExpandWidth(true)), amount, step);
                if (GUILayout.Button("Stop")) stop.Cancel();
                return;
            }
            string why = campaign.Problem(); bool looking = campaign.targets.Any(t => t.looking);
            using (new EditorGUI.DisabledScope(why != null || looking)) if (GUILayout.Button("Create", big)) { Create(); GUIUtility.ExitGUI(); }
            if (why != null && !looking) GUILayout.Label(why, warn);
            if (failure != null) GUILayout.Label(failure, bad);
            if (doneText == null) return;
            using (new EditorGUILayout.VerticalScope(box))
            {
                GUILayout.Label("Done", EditorStyles.boldLabel); GUILayout.Label(doneText, small);
                if (pageMade)
                {
                    string folder = SuperBuilder.PageFolder(campaign);
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        if (GUILayout.Button("Try it with this computer's camera", GUILayout.Height(28))) { try { Application.OpenURL(LocalPreview.Start(folder)); } catch (Exception e) { failure = e.Message; } }
                        if (GUILayout.Button("Show the folder", GUILayout.Height(28))) EditorUtility.RevealInFinder(folder + "/index.html");
                    }
                    GUILayout.Label("To go live, upload everything in that folder to any https address and put that address in your QR code.", small);
                }
                if (sceneMade) GUILayout.Label("The scene " + SuperBuilder.ScenePath(campaign) + " is open. Build it as usual (File > Build Settings); its video is added to the build automatically.", small);
            }
        }
    }
}
