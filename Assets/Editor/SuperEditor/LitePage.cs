using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;

namespace Arrise.SuperEditor
{
    /// <summary>One printed picture and the video that belongs to it.</summary>
    public class LiteTarget
    {
        public string id;
        /// <summary>The poster, any size and format ffmpeg reads.</summary>
        public string imagePath;
        /// <summary>A video made by <see cref="ARMedia.Convert"/>.</summary>
        public ConvertResult video;
        /// <summary>Middle and size of the video in poster widths. (0,0) is the middle of the poster, y up.</summary>
        public float x, y, width = 1f, height = 1f;
        /// <summary>How far the video stands out of the paper, in poster widths. 0 = flat on it.</summary>
        public float pop;
        public string buttonLabel = "", buttonUrl = "";
    }

    public class LiteOptions
    {
        public string title = "AR", headline = "", intro = "", hint = "Point your camera at the picture";
        /// <summary>First part is drawn in a coloured box, the second beside it.</summary>
        public string brandBox = "AR", brandText = "RISE";
        public string accent = "#e50914";
        /// <summary>64 character dashboard key. Empty = no tracking.</summary>
        public string analyticsKey = "";
        public string analyticsUrl = "https://dashboard.rionick.com/tracker/ar-analytics.js";

        public bool playInCentre, keepPlaying = true, loop = true, resume = true, closeButton = true, sound = true;
        public float glide = 0.7f, fill = 0.92f, softEdge = 0.12f, dim = 0.6f, glow = 0.75f, glowSize = 2.4f;
        public float follow = 1f, depth = 1f, recentre = 0.6f, smooth = 0.16f;
    }

    /// <summary>
    /// Writes the lite AR page: a folder that can be uploaded to any https host as it is.
    /// No Unity build is involved. Contains no Unity calls.
    /// </summary>
    public static class LitePage
    {
        /// <param name="player">Folder with index.html, arlite.js and tracker.js (Tools/ARLite).</param>
        /// <param name="safety">ar-safety.js, the one file shared with the Unity page (it lives in the iTracker WebGL template).</param>
        /// <returns>Total size of the page in bytes.</returns>
        public static long Build(string player, string safety, string output, LiteOptions o, IList<LiteTarget> targets)
        {
            if (targets == null || targets.Count == 0) throw new ArgumentException("At least one picture is needed.");
            foreach (string f in new[] { "index.html", "arlite.js", "tracker.js" })
                if (!File.Exists(Path.Combine(player, f))) throw new FileNotFoundException("The lite player is incomplete: " + Path.Combine(player, f));
            if (!File.Exists(safety)) throw new FileNotFoundException("The lite player is incomplete: " + safety);

            Directory.CreateDirectory(output);
            string stamp = DateTime.UtcNow.ToString("yyMMddHHmmss", CultureInfo.InvariantCulture);
            var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "index.html", "arlite.js", "tracker.js", "ar-safety.js" };
            var list = new StringBuilder();
            string firstPoster = null; double ratio = 1;

            for (int i = 0; i < targets.Count; i++)
            {
                LiteTarget t = targets[i];
                string image = "target" + (i + 1) + ".jpg", video = "video" + (i + 1) + ".mp4";
                ARMedia.SaveJpeg(t.imagePath, Path.Combine(output, image), 900);
                string to = Path.GetFullPath(Path.Combine(output, video));
                if (!string.Equals(Path.GetFullPath(t.video.path), to, StringComparison.OrdinalIgnoreCase)) File.Copy(t.video.path, to, true);
                wanted.Add(image); wanted.Add(video);
                if (firstPoster == null)
                {
                    int w, h; ARMedia.ImageSize(Path.Combine(output, image), out w, out h);
                    firstPoster = image; ratio = w / (double)h;
                }
                if (i > 0) list.Append(',');
                list.Append("\n{\"id\":").Append(Json(string.IsNullOrEmpty(t.id) ? "target" + (i + 1) : t.id))
                    .Append(",\"image\":").Append(Json(image + "?v=" + stamp))
                    .Append(",\"src\":{\"url\":").Append(Json(video + "?v=" + stamp)).Append(",\"mode\":").Append(Json(t.video.mode)).Append(",\"layout\":").Append(Json(t.video.layout)).Append('}')
                    .Append(",\"rect\":{\"x\":").Append(N(t.x)).Append(",\"y\":").Append(N(t.y)).Append(",\"w\":").Append(N(t.width)).Append(",\"h\":").Append(N(t.height)).Append('}')
                    .Append(",\"pop\":").Append(N(t.pop));
                if (!string.IsNullOrWhiteSpace(t.buttonUrl))
                    list.Append(",\"cta\":{\"label\":").Append(Json(string.IsNullOrWhiteSpace(t.buttonLabel) ? "Learn more" : t.buttonLabel.Trim())).Append(",\"url\":").Append(Json(SafeUrl(t.buttonUrl))).Append('}');
                list.Append('}');
            }

            string config = "{\"tracker\":" + Json("tracker.js?v=" + stamp) + ",\"options\":{" +
                "\"play\":" + Json(o.playInCentre ? "centre" : "poster") + ",\"keepPlaying\":" + B(o.keepPlaying) + ",\"loop\":" + B(o.loop) + ",\"resume\":" + B(o.resume) +
                ",\"close\":" + B(o.closeButton) + ",\"sound\":" + B(o.sound) + ",\"glide\":" + N(o.glide) + ",\"fill\":" + N(o.fill) + ",\"softEdge\":" + N(o.softEdge) +
                ",\"dim\":" + N(o.dim) + ",\"glow\":" + N(o.glow) + ",\"glowSize\":" + N(o.glowSize) + ",\"follow\":" + N(o.follow) + ",\"depth\":" + N(o.depth) +
                ",\"recentre\":" + N(o.recentre) + ",\"smooth\":" + N(o.smooth) + "},\"targets\":[" + list + "\n]}";

            string brand = string.IsNullOrWhiteSpace(o.brandBox + o.brandText) ? "" :
                (string.IsNullOrWhiteSpace(o.brandBox) ? "" : "<b>" + H(o.brandBox) + "</b>") + "<span>" + H(o.brandText) + "</span>";
            string key = (o.analyticsKey ?? "").Trim();
            string tag = key.Length == 0 ? "" : "<script async src=\"" + H(o.analyticsUrl) + "\" data-project=\"" + H(key) + "\"></script>";

            string html = File.ReadAllText(Path.Combine(player, "index.html"), Encoding.UTF8);
            var fill = new Dictionary<string, string>
            {
                { "TITLE", H(o.title) }, { "HEADLINE", H(Or(o.headline, o.title)) },
                { "INTRO", H(Or(o.intro, "Point your camera at the picture and watch it come alive.")) }, { "HINT", H(o.hint) },
                { "BRAND", brand }, { "ACCENT", Colour(o.accent) }, { "POSTER", firstPoster + "?v=" + stamp }, { "RATIO", N(ratio) },
                { "ANALYTICS", tag }, { "VERSION", stamp }, { "CONFIG", config },
            };
            foreach (var f in fill) html = html.Replace("{{" + f.Key + "}}", f.Value);

            File.WriteAllText(Path.Combine(output, "index.html"), html, new UTF8Encoding(false));
            File.Copy(Path.Combine(player, "arlite.js"), Path.Combine(output, "arlite.js"), true);
            File.Copy(Path.Combine(player, "tracker.js"), Path.Combine(output, "tracker.js"), true);
            File.Copy(safety, Path.Combine(output, "ar-safety.js"), true);

            // Only files this builder itself names are ever cleaned up (left from a bigger campaign).
            for (int i = targets.Count + 1; i <= 50; i++)
                foreach (string f in new[] { "target" + i + ".jpg", "video" + i + ".mp4" })
                    if (!wanted.Contains(f) && File.Exists(Path.Combine(output, f))) File.Delete(Path.Combine(output, f));

            long total = 0; foreach (string f in wanted) total += new FileInfo(Path.Combine(output, f)).Length;
            return total;
        }

        static string Or(string a, string b) => string.IsNullOrWhiteSpace(a) ? b : a;
        static string B(bool v) => v ? "true" : "false";
        static string N(double v) => v.ToString("0.#####", CultureInfo.InvariantCulture);
        static string H(string s) => WebUtility.HtmlEncode(s ?? "");
        static string Colour(string s) => System.Text.RegularExpressions.Regex.IsMatch(s ?? "", "^#[0-9a-fA-F]{6}$") ? s : "#e50914";

        /// <summary>Adds https:// when it was left out, and refuses anything that would run as a script.</summary>
        public static string SafeUrl(string url)
        {
            url = (url ?? "").Trim();
            if (url.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) || url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("This button link is not a web address: " + url);
            return System.Text.RegularExpressions.Regex.IsMatch(url, "^[a-zA-Z][a-zA-Z0-9+.-]*:") ? url : "https://" + url;
        }

        /// <summary>JSON text that is also safe inside a script element.</summary>
        static string Json(string s)
        {
            var b = new StringBuilder("\"");
            foreach (char c in s ?? "")
            {
                if (c == '"' || c == '\\') b.Append('\\').Append(c);
                else if (c < 32 || c == '<' || c == '>' || c == '&' || c == '\u2028' || c == '\u2029') b.Append("\\u").Append(((int)c).ToString("x4"));
                else b.Append(c);
            }
            return b.Append('"').ToString();
        }
    }
}
