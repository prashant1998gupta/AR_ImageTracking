using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Imagine.WebAR;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Video;

namespace Arrise.SuperEditor
{
    /// <summary>Turns a <see cref="SuperCampaign"/> into a web page and / or a Unity scene.</summary>
    public static class SuperBuilder
    {
        public const string TemplateScene = "Assets/Scenes_1/Demo-Video.unity";
        public const string AssetFolder = "Assets/AR_Assets/Campaigns";

        public static string ProjectRoot => Path.GetDirectoryName(Application.dataPath).Replace('\\', '/');
        /// <summary>Converted videos. Outside Assets, so Unity neither imports them nor packs them into every build.</summary>
        public static string VideoFolder => ProjectRoot + "/ARVideos";
        public static string PageFolder(SuperCampaign c) => ProjectRoot + "/WebGLBuild/" + c.Slug + "_Lite";
        public static string ScenePath(SuperCampaign c) => "Assets/Scenes_1/" + c.Slug + ".unity";
        public static string CampaignFile(SuperCampaign c) => VideoFolder + "/" + c.Slug + ".campaign.json";

        /// <summary>A target after its video has been converted.</summary>
        [Serializable]
        public class Ready
        {
            public string key;                  // what it was made from, to skip work that is already done
            public ConvertResult video;
            public ARMedia.Placement place;
            [NonSerialized] public SuperTarget target;
            public float pop;
        }

        public class Paths { public string root, videos, page, player; }
        public static Paths GetPaths(SuperCampaign c) =>
            new Paths { root = ProjectRoot, videos = VideoFolder, page = PageFolder(c), player = ProjectRoot + "/Tools/ARLite" };

        static ARMedia.ConvertOptions Options(SuperCampaign c, SuperTarget t)
        {
            var o = new ARMedia.ConvertOptions { keyStrength = t.keyStrength, keepAudio = c.sound };
            if (c.quality == VideoQuality.Light) { o.quality = 29; o.maxShort = 540; o.maxLong = 960; }
            if (c.quality == VideoQuality.Crisp) { o.quality = 23; o.maxShort = 960; o.maxLong = 1600; }
            return o;
        }

        // ---------------------------------------------------------------- step 1: media (any thread)

        public static List<Ready> PrepareMedia(SuperCampaign c, Paths paths, Action<string, float> report, CancellationToken stop)
        {
            c.FixIds();
            Directory.CreateDirectory(paths.videos);
            var done = new List<Ready>();
            for (int i = 0; i < c.targets.Count; i++)
            {
                SuperTarget t = c.targets[i]; float from = i / (float)c.targets.Count, part = 1f / c.targets.Count;
                string label = c.targets.Count > 1 ? t.id + ": " : "";
                string output = paths.videos + "/" + c.Slug + "_" + t.id + ".mp4", note = output + ".json";
                string key = string.Join("|", t.videoPath, File.GetLastWriteTimeUtc(t.videoPath).Ticks, t.posterPath, File.GetLastWriteTimeUtc(t.posterPath).Ticks,
                                         t.kindOverride, t.keyStrength.ToString("0.000"), c.quality, c.sound, "v5");
                Ready r = null;
                if (File.Exists(output) && File.Exists(note))
                {
                    try { r = JsonUtility.FromJson<Ready>(File.ReadAllText(note)); } catch (ArgumentException) { r = null; }
                    if (r != null && (r.key != key || r.video == null || r.place == null)) r = null;
                    if (r != null) r.video.path = output;
                }
                if (r == null)
                {
                    report(label + "Looking at the video", from);
                    VideoInfo info = t.info ?? ARMedia.Analyse(t.videoPath, stop);
                    if (t.kindOverride >= 0) info = WithKind(info, (VideoKind)t.kindOverride);
                    report(label + "Converting the video", from + part * 0.05f);
                    ConvertResult v = ARMedia.Convert(info, output, Options(c, t), p => report(label + "Converting the video", from + part * (0.05f + 0.75f * p)), stop);
                    report(label + "Lining the video up with the picture", from + part * 0.85f);
                    r = new Ready { key = key, video = v, place = ARMedia.FindPlacement(t.posterPath, v, stop) };
                    File.WriteAllText(note, JsonUtility.ToJson(r, true));
                }
                r.target = t;
                r.pop = t.autoPlace ? (r.video.mode == "packed" && !r.place.matched ? 0.06f : 0f) : t.pop;
                if (!t.autoPlace)
                    r.place = new ARMedia.Placement { x = t.x, y = t.y, width = t.width, height = t.width * r.video.height / r.video.width };
                done.Add(r);
                stop.ThrowIfCancellationRequested();
            }
            return done;
        }

        /// <summary>The user knows better than the detection: fill in what that kind of video needs.</summary>
        static VideoInfo WithKind(VideoInfo info, VideoKind kind)
        {
            if (info.kind == kind) return info;
            info.kind = kind;
            if (kind == VideoKind.GreenScreen) { info.keyR = 0; info.keyG = 255; info.keyB = 0; }
            if (kind == VideoKind.BlueScreen) { info.keyR = 0; info.keyG = 0; info.keyB = 255; }
            return info;
        }

        // ---------------------------------------------------------------- step 2: page (any thread)

        public static long BuildPage(SuperCampaign c, Paths paths, List<Ready> media)
        {
            var o = new LiteOptions
            {
                title = c.name, headline = c.headline, intro = c.intro, accent = c.accent, brandBox = c.brandBox, brandText = c.brandText,
                analyticsKey = c.analyticsKey, playInCentre = c.playInCentre, keepPlaying = c.keepPlaying, loop = c.loop,
                closeButton = c.closeButton, sound = c.sound,
            };
            if (media.Count > 1) o.hint = "Point your camera at one of the pictures";
            return LitePage.Build(paths.player, ProjectRoot + "/Assets/WebGLTemplates/iTracker/ar-safety.js", paths.page, o, media.Select(r => new LiteTarget
            {
                id = r.target.id, imagePath = r.target.posterPath, video = r.video, x = r.place.x, y = r.place.y, width = r.place.width, height = r.place.height,
                pop = r.pop, buttonLabel = r.target.buttonLabel, buttonUrl = r.target.buttonUrl,
            }).ToList());
        }

        // ---------------------------------------------------------------- step 3: Unity scene (main thread)

        public static string BuildScene(SuperCampaign c, List<Ready> media)
        {
            if (!File.Exists(TemplateScene)) throw new FileNotFoundException("The template scene is missing: " + TemplateScene);
            string folder = AssetFolder + "/" + c.Slug, scene = ScenePath(c);
            Directory.CreateDirectory(folder);

            // pictures and one still per video, so the scene shows the real result while editing
            foreach (Ready r in media)
            {
                ARMedia.SaveJpeg(r.target.posterPath, PosterPath(c, r), 1024, 3);
                ARMedia.SaveFrame(r.video.path, StillPath(c, r), Math.Max(0.1, ARMedia.Probe(r.video.path).duration * 0.35), 512);
            }
            AssetDatabase.Refresh();
            foreach (Ready r in media)
            {
                Import(PosterPath(c, r), 1024);
                Import(StillPath(c, r), 512);
            }

            // Overwriting in place keeps the scene's identity (build settings, references).
            File.Copy(TemplateScene, scene, true);
            AssetDatabase.ImportAsset(scene, ImportAssetOptions.ForceUpdate);
            var opened = EditorSceneManager.OpenScene(scene, OpenSceneMode.Single);

            var tracker = UnityEngine.Object.FindFirstObjectByType<ImageTracker>(FindObjectsInactive.Include);
            if (tracker == null) throw new InvalidOperationException("The template scene has no ImageTracker.");
            var so = new SerializedObject(tracker);
            SerializedProperty list = so.FindProperty("imageTargets");
            Transform first = null;
            for (int i = 0; i < list.arraySize; i++)
            {
                var tr = (Transform)list.GetArrayElementAtIndex(i).FindPropertyRelative("transform").objectReferenceValue;
                if (tr == null) continue;
                if (first == null && tr.GetComponentInChildren<CDNARVideoController>(true) != null) first = tr;
                else UnityEngine.Object.DestroyImmediate(tr.gameObject);
            }
            if (first == null) throw new InvalidOperationException("The template scene has no picture with a video on it.");

            var slots = new List<Transform> { first };
            for (int i = 1; i < media.Count; i++) slots.Add(UnityEngine.Object.Instantiate(first.gameObject, first.parent).transform);
            list.arraySize = media.Count;
            for (int i = 0; i < media.Count; i++)
            {
                FillSlot(c, media[i], slots[i], folder);
                SerializedProperty e = list.GetArrayElementAtIndex(i);
                e.FindPropertyRelative("id").stringValue = GlobalId(c, media[i]);
                e.FindPropertyRelative("transform").objectReferenceValue = slots[i];
            }
            so.ApplyModifiedPropertiesWithoutUndo();

            var settings = UnityEngine.Object.FindFirstObjectByType<CampaignSettings>(FindObjectsInactive.Include);
            if (settings == null) settings = new GameObject("CampaignSettings").AddComponent<CampaignSettings>();
            settings.campaignName = c.name; settings.huntEnabled = false; settings.analyticsApiKey = (c.analyticsKey ?? "").Trim();
            EditorUtility.SetDirty(settings);

            RegisterTargets(c, media);
            EditorSceneManager.MarkSceneDirty(opened);
            if (!EditorSceneManager.SaveScene(opened)) throw new IOException("Unity could not save " + scene);
            AddToBuild(scene, c.buildSceneNext);
            AssetDatabase.SaveAssets();
            return scene;
        }

        // Target ids and picture file names are shared by all campaigns in this project.
        static string GlobalId(SuperCampaign c, Ready r) => c.Slug + "_" + r.target.id;
        static string PosterPath(SuperCampaign c, Ready r) => AssetFolder + "/" + c.Slug + "/" + GlobalId(c, r) + ".jpg";
        static string StillPath(SuperCampaign c, Ready r) => AssetFolder + "/" + c.Slug + "/" + GlobalId(c, r) + "_still.png";

        static void Import(string path, int size)
        {
            var imp = AssetImporter.GetAtPath(path) as TextureImporter;
            if (imp == null) throw new IOException("Unity could not import " + path);
            imp.maxTextureSize = size; imp.mipmapEnabled = false; imp.npotScale = TextureImporterNPOTScale.None;
            imp.wrapMode = TextureWrapMode.Clamp; imp.alphaSource = TextureImporterAlphaSource.None;
            imp.SaveAndReimport();
        }

        static T Need<T>(GameObject g) where T : Component { var c = g.GetComponent<T>(); return c != null ? c : g.AddComponent<T>(); }

        static T SaveAsset<T>(T asset, string path) where T : UnityEngine.Object
        {
            var old = AssetDatabase.LoadAssetAtPath<T>(path);
            if (old == null) { AssetDatabase.CreateAsset(asset, path); return asset; }
            EditorUtility.CopySerialized(asset, old); old.name = Path.GetFileNameWithoutExtension(path);
            UnityEngine.Object.DestroyImmediate(asset); EditorUtility.SetDirty(old); return old;
        }

        static Mesh Quad(float w, float h, string path)
        {
            var m = new Mesh
            {
                vertices = new[] { new Vector3(-w / 2, -h / 2), new Vector3(w / 2, -h / 2), new Vector3(-w / 2, h / 2), new Vector3(w / 2, h / 2) },
                uv = new[] { new Vector2(0, 0), new Vector2(1, 0), new Vector2(0, 1), new Vector2(1, 1) },
                normals = new[] { Vector3.back, Vector3.back, Vector3.back, Vector3.back },
                triangles = new[] { 0, 2, 1, 2, 3, 1 },
            };
            m.RecalculateBounds();
            return SaveAsset(m, path);
        }

        static void FillSlot(SuperCampaign c, Ready r, Transform slot, string folder)
        {
            string id = GlobalId(c, r), basePath = folder + "/" + id;
            var poster = AssetDatabase.LoadAssetAtPath<Texture2D>(PosterPath(c, r));
            float aspect = poster.height / (float)poster.width;
            slot.name = id; slot.localScale = Vector3.one; slot.gameObject.SetActive(true);

            var cdn = slot.GetComponentInChildren<CDNARVideoController>(true);
            GameObject child = cdn.gameObject;
            child.name = id + " vid"; child.SetActive(true);

            // The printed picture itself. Drawn in the editor to line things up, not over the real print.
            var paper = new Material(Shader.Find("Unlit/Texture")) { mainTexture = poster };
            paper = SaveAsset(paper, basePath + "_Paper.mat");
            Need<MeshFilter>(slot.gameObject).sharedMesh = Quad(1, aspect, basePath + "_Paper.asset");
            var paperView = Need<MeshRenderer>(slot.gameObject);
            paperView.sharedMaterial = paper; paperView.enabled = false;

            bool packed = r.video.mode == "packed";
            Material film;
            if (packed)
            {
                Shader s = Shader.Find("ARRISE/Video Card");
                if (s == null) throw new InvalidOperationException("The shader ARRISE/Video Card is missing (Assets/Resources/ARVideo).");
                film = new Material(s) { mainTexture = AssetDatabase.LoadAssetAtPath<Texture2D>(StillPath(c, r)) };
                film.SetFloat("_Mode", r.video.layout == "v" ? 3 : 2);
            }
            else film = new Material(Shader.Find("Unlit/Texture")) { mainTexture = AssetDatabase.LoadAssetAtPath<Texture2D>(StillPath(c, r)) };
            film = SaveAsset(film, basePath + "_Video.mat");

            Need<MeshFilter>(child).sharedMesh = Quad(r.place.width, r.place.height, basePath + "_Video.asset");
            var filmView = Need<MeshRenderer>(child);
            filmView.sharedMaterial = film; filmView.enabled = true;
            child.transform.localPosition = new Vector3(r.place.x, r.place.y, -0.002f - r.pop);
            child.transform.localRotation = Quaternion.identity; child.transform.localScale = Vector3.one;

            var vp = child.GetComponent<VideoPlayer>();
            if (vp == null) throw new InvalidOperationException("The template's video object has no VideoPlayer.");
            vp.source = VideoSource.Url; vp.url = ""; vp.renderMode = VideoRenderMode.MaterialOverride;
            vp.targetMaterialRenderer = filmView; vp.targetMaterialProperty = "_MainTex";

            cdn.cdnVideoUrl = LocalVideos.UrlPrefix + Path.GetFileName(r.video.path);
            cdn.webGLSoundTargetKey = id;
            cdn.videoFormat = !packed ? CDNARVideoController.VideoFormat.Normal
                : r.video.layout == "v" ? CDNARVideoController.VideoFormat.TransparentStacked : CDNARVideoController.VideoFormat.TransparentSideBySide;
            cdn.loopVideo = c.loop; cdn.showInScreenCentre = c.playInCentre; cdn.keepPlayingWhenTargetLost = c.keepPlaying; cdn.showCloseButton = c.closeButton;
            EditorUtility.SetDirty(cdn); EditorUtility.SetDirty(vp);
        }

        static void RegisterTargets(SuperCampaign c, List<Ready> media)
        {
            var gs = Resources.Load<ImageTrackerGlobalSettings>("ImageTrackerGlobalSettings");
            if (gs == null) throw new InvalidOperationException("ImageTrackerGlobalSettings was not found.");
            if (gs.imageTargetInfos == null) gs.imageTargetInfos = new List<ImageTargetInfo>();
            foreach (Ready r in media)
            {
                string id = GlobalId(c, r); var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(PosterPath(c, r));
                ImageTargetInfo info = gs.imageTargetInfos.FirstOrDefault(i => i.id == id);
                if (info != null) info.texture = tex; else gs.imageTargetInfos.Add(new ImageTargetInfo { id = id, texture = tex });
            }
            EditorUtility.SetDirty(gs);
        }

        static void AddToBuild(string scene, bool next)
        {
            var list = EditorBuildSettings.scenes.Where(s => s.path != scene).ToList();
            if (next)
            {
                // the first ticked scene is the one that gets built: keep the others listed, unticked
                foreach (var s in list) s.enabled = false;
                list.Insert(0, new EditorBuildSettingsScene(scene, true));
            }
            else list.Add(new EditorBuildSettingsScene(scene, true));
            EditorBuildSettings.scenes = list.ToArray();
        }

        // ---------------------------------------------------------------- everything, without the window

        /// <summary>For scripts: Unity -batchmode -executeMethod Arrise.SuperEditor.SuperBuilder.FromCommandLine -campaign file.json</summary>
        public static void FromCommandLine()
        {
            string[] a = Environment.GetCommandLineArgs(); int i = Array.IndexOf(a, "-campaign");
            if (i < 0 || i + 1 >= a.Length) throw new ArgumentException("Give the campaign file with -campaign <file.json>");
            var c = JsonUtility.FromJson<SuperCampaign>(File.ReadAllText(a[i + 1]));
            string bad = c.Problem(); if (bad != null) throw new InvalidOperationException(bad);
            Paths p = GetPaths(c); string last = "";
            List<Ready> media = PrepareMedia(c, p, (s, f) => { if (s != last) Debug.Log("[Super Editor] " + (last = s)); }, CancellationToken.None);
            foreach (Ready r in media)
                Debug.Log("[Super Editor] " + r.target.id + ": " + r.video.mode + "/" + r.video.layout + " " + r.video.width + "x" + r.video.height + ", " + r.video.bytes / 1024 +
                          " KB, " + (r.place.matched ? "lined up with the picture" : "centred") + " (" + r.place.x + ", " + r.place.y + ", " + r.place.width + ")");
            if (c.makePage) Debug.Log("[Super Editor] Page: " + p.page + ", " + BuildPage(c, p, media) / 1024 + " KB");
            if (c.makeScene) Debug.Log("[Super Editor] Scene: " + BuildScene(c, media));
            Save(c);
        }

        public static void Save(SuperCampaign c)
        {
            Directory.CreateDirectory(VideoFolder);
            File.WriteAllText(CampaignFile(c), JsonUtility.ToJson(c, true));
        }
    }
}
