using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace Arrise.SuperEditor
{
    public enum VideoQuality { Light, Balanced, Crisp }

    /// <summary>One printed picture with its video, as entered in the Super Editor.</summary>
    [Serializable]
    public class SuperTarget
    {
        public string id = "";
        public string posterPath = "", videoPath = "";

        /// <summary>-1 = decide automatically, otherwise a <see cref="VideoKind"/>.</summary>
        public int kindOverride = -1;
        [Range(0, 1)] public float keyStrength = 0.5f;

        /// <summary>Find the place on the poster automatically. Off = use the numbers below.</summary>
        public bool autoPlace = true;
        public float x, y, width = 1f, pop;

        public string buttonLabel = "", buttonUrl = "";

        // found out while the window is open; not saved
        [NonSerialized] public VideoInfo info;
        [NonSerialized] public ARMedia.TargetScore score;
        [NonSerialized] public string problem;
        [NonSerialized] public bool looking;
        [NonSerialized] public Texture2D posterThumb, videoThumb;

        public bool Complete => !string.IsNullOrEmpty(posterPath) && !string.IsNullOrEmpty(videoPath);
    }

    /// <summary>Everything the Super Editor needs to make one AR experience. Saved as JSON so it can be reopened.</summary>
    [Serializable]
    public class SuperCampaign
    {
        public string name = "", headline = "", intro = "";
        public string accent = "#e50914", brandBox = "AR", brandText = "RISE";
        public string analyticsKey = "";
        public bool playInCentre, keepPlaying = true, loop = true, closeButton = true, sound = true;
        public VideoQuality quality = VideoQuality.Balanced;
        public bool makePage = true, makeScene, buildSceneNext = true;
        public List<SuperTarget> targets = new List<SuperTarget>();

        public string Slug => Slugify(name, "Campaign");

        public static string Slugify(string s, string fallback)
        {
            var b = new StringBuilder();
            foreach (char c in s ?? "")
            {
                if (c < 128 && char.IsLetterOrDigit(c)) b.Append(c);
                else if (b.Length > 0 && b[b.Length - 1] != '_') b.Append('_');
            }
            string r = b.ToString().Trim('_');
            if (r.Length > 40) r = r.Substring(0, 40).Trim('_');
            return r.Length == 0 ? fallback : r;
        }

        /// <summary>First thing that stops this campaign from being made, or null.</summary>
        public string Problem()
        {
            if (string.IsNullOrWhiteSpace(name)) return "Give the campaign a name.";
            if (targets.Count == 0) return "Drop a picture and a video first.";
            for (int i = 0; i < targets.Count; i++)
            {
                SuperTarget t = targets[i]; string n = targets.Count > 1 ? " for picture " + (i + 1) : "";
                if (string.IsNullOrEmpty(t.posterPath)) return "Add the printed picture" + n + ".";
                if (!File.Exists(t.posterPath)) return "The picture is no longer there: " + t.posterPath;
                if (string.IsNullOrEmpty(t.videoPath)) return "Add the video" + n + ".";
                if (!File.Exists(t.videoPath)) return "The video is no longer there: " + t.videoPath;
                if (!string.IsNullOrEmpty(t.problem)) return t.problem;
                try { if (!string.IsNullOrWhiteSpace(t.buttonUrl)) LitePage.SafeUrl(t.buttonUrl); }
                catch (ArgumentException e) { return e.Message; }
            }
            string key = (analyticsKey ?? "").Trim();
            if (key.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(key, "^[0-9a-fA-F]{64}$")) return "The analytics key should be 64 characters (0-9, a-f). Leave it empty for no tracking.";
            if (!makePage && !makeScene) return "Choose at least one thing to make.";
            return null;
        }

        /// <summary>Ids name the targets everywhere, so they have to be filled in, clean and different.</summary>
        public void FixIds()
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (SuperTarget t in targets)
            {
                string wanted = Slugify(string.IsNullOrWhiteSpace(t.id) ? Path.GetFileNameWithoutExtension(t.posterPath) : t.id, "Target"), id = wanted;
                for (int n = 2; !used.Add(id); n++) id = wanted + "_" + n;
                t.id = id;
            }
        }
    }
}
