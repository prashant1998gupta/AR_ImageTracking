using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Arrise.SuperEditor
{
    /// <summary>What the dropped video turned out to be.</summary>
    public enum VideoKind
    {
        /// <summary>An ordinary, fully opaque video.</summary>
        Normal,
        GreenScreen,
        BlueScreen,
        /// <summary>Has a real transparency channel (WebM with alpha, ProRes 4444, HEVC alpha, GIF...).</summary>
        Transparent,
        /// <summary>Already colour + mask, side by side (colour left, mask right).</summary>
        SplitSideBySide,
        /// <summary>Already colour + mask, stacked (colour top, mask bottom).</summary>
        SplitStacked,
    }

    public class VideoInfo
    {
        public string path;
        public int width, height;
        public double fps, duration;
        public bool hasAudio, alphaTagged;
        public string codec = "", pixelFormat = "", colourSpace = "";
        public long bytes;

        public VideoKind kind;
        /// <summary>Colour of the screen to remove, for GreenScreen / BlueScreen.</summary>
        public byte keyR, keyG, keyB;
        /// <summary>Plain-language reasons a phone could struggle with the original file.</summary>
        public List<string> warnings = new List<string>();

        public bool SeeThrough => kind != VideoKind.Normal;
    }

    [Serializable]
    public class ConvertResult
    {
        public string path;
        public long bytes;
        /// <summary>"normal" or "packed".</summary>
        public string mode;
        /// <summary>"h" = colour left / mask right, "v" = colour top / mask bottom.</summary>
        public string layout = "h";
        /// <summary>Size of the visible picture (one half of a packed file).</summary>
        public int width, height;
        /// <summary>The part of the original picture that was kept, as fractions (x, y from the top left).</summary>
        public double cropX, cropY, cropW = 1, cropH = 1;
    }

    /// <summary>
    /// Everything the Super Editor does to media files. Uses ffmpeg for reading and writing; the
    /// green-screen removal itself is done here so edges, hair and shadows stay soft.
    /// Contains no Unity calls: it runs on a background thread.
    /// </summary>
    public static class ARMedia
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        /// <summary>Folder of ffmpeg set by the user, tried first. Empty = search.</summary>
        public static string ToolFolder = "";

        // ================================================================= tools

        public static string FindTool(string name)
        {
            string exe = Path.DirectorySeparatorChar == '\\' ? name + ".exe" : name;
            var places = new List<string>();
            if (!string.IsNullOrEmpty(ToolFolder)) places.Add(ToolFolder);
            places.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator));
            places.Add("/opt/homebrew/bin"); places.Add("/usr/local/bin"); places.Add("/usr/bin");
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(local))
            {
                places.Add(Path.Combine(local, "Microsoft", "WinGet", "Links"));
                try
                {
                    string packs = Path.Combine(local, "Microsoft", "WinGet", "Packages");
                    if (Directory.Exists(packs))
                        foreach (string d in Directory.GetDirectories(packs, "*FFmpeg*"))
                            foreach (string f in Directory.GetFiles(d, exe, SearchOption.AllDirectories)) places.Add(Path.GetDirectoryName(f));
                }
                catch (Exception) { /* a folder we may not read: just not a candidate */ }
            }
            foreach (string p in places)
            {
                try { string f = Path.Combine(p.Trim().Trim('"'), exe); if (File.Exists(f)) return f; }
                catch (ArgumentException) { /* malformed PATH entry */ }
            }
            return null;
        }

        public static bool ToolsReady => FindTool("ffmpeg") != null && FindTool("ffprobe") != null;

        static string Q(string s) => "\"" + s.Replace("\"", "\\\"") + "\"";
        static string N(double v) => v.ToString("0.######", Inv);

        static Process Start(string tool, string args, bool input, bool output, StringBuilder errors)
        {
            string exe = FindTool(tool);
            if (exe == null) throw new InvalidOperationException(tool + " was not found. Install ffmpeg, then try again.");
            var p = new Process
            {
                StartInfo = new ProcessStartInfo(exe, args)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = input, RedirectStandardOutput = output, RedirectStandardError = true,
                }
            };
            p.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (errors) { if (errors.Length < 8000) errors.AppendLine(e.Data); } };
            p.Start();
            p.BeginErrorReadLine();
            return p;
        }

        static byte[] RunBytes(string tool, string args, CancellationToken stop = default)
        {
            var err = new StringBuilder();
            using (var p = Start(tool, args, false, true, err))
            using (stop.Register(() => Kill(p)))
            using (var ms = new MemoryStream())
            {
                p.StandardOutput.BaseStream.CopyTo(ms);
                p.WaitForExit();
                stop.ThrowIfCancellationRequested();
                if (p.ExitCode != 0) throw new InvalidOperationException(tool + " failed: " + LastLine(err));
                return ms.ToArray();
            }
        }

        static void Kill(Process p) { try { if (!p.HasExited) p.Kill(); } catch (InvalidOperationException) { } }
        static string LastLine(StringBuilder b)
        {
            lock (b)
            {
                var l = b.ToString().Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
                return l.Length == 0 ? "no details given" : string.Join(" / ", l.Skip(Math.Max(0, l.Length - 3)));
            }
        }

        static int ReadFully(Stream s, byte[] buf)
        {
            int got = 0, n;
            while (got < buf.Length && (n = s.Read(buf, got, buf.Length - got)) > 0) got += n;
            return got;
        }

        // ================================================================= look at a file

        public static VideoInfo Probe(string path)
        {
            if (!File.Exists(path)) throw new FileNotFoundException("File not found: " + path);
            string text = Encoding.UTF8.GetString(RunBytes("ffprobe",
                "-v error -show_entries stream=codec_type,codec_name,pix_fmt,width,height,avg_frame_rate,r_frame_rate,color_space:" +
                "stream_tags=alpha_mode:stream_side_data=rotation:format=duration -of default=noprint_wrappers=0 " + Q(path)));

            var v = new VideoInfo { path = path, bytes = new FileInfo(path).Length };
            int turn = 0;
            foreach (Match m in Regex.Matches(text, @"\[STREAM\](.*?)\[/STREAM\]", RegexOptions.Singleline))
            {
                string b = m.Groups[1].Value;
                string type = Field(b, "codec_type");
                if (type == "audio") { v.hasAudio = true; continue; }
                if (type != "video" || v.width > 0) continue;
                v.codec = Field(b, "codec_name"); v.pixelFormat = Field(b, "pix_fmt"); v.colourSpace = Field(b, "color_space");
                int.TryParse(Field(b, "width"), NumberStyles.Integer, Inv, out v.width);
                int.TryParse(Field(b, "height"), NumberStyles.Integer, Inv, out v.height);
                v.fps = Rate(Field(b, "avg_frame_rate")); if (v.fps <= 0) v.fps = Rate(Field(b, "r_frame_rate"));
                v.alphaTagged = Field(b, "TAG:alpha_mode") == "1" || Field(b, "TAG:ALPHA_MODE") == "1" ||
                                Regex.IsMatch(v.pixelFormat, "^(yuva|rgba|bgra|argb|abgr|gbrap|ya|pal8)");
                double r; if (double.TryParse(Field(b, "rotation"), NumberStyles.Float, Inv, out r)) turn = (int)Math.Abs(r) % 180;
            }
            if (v.width <= 0 || v.height <= 0) throw new InvalidOperationException("No picture was found in this file.");
            if (turn == 90) { int t = v.width; v.width = v.height; v.height = t; }
            double.TryParse(Field(text, "duration"), NumberStyles.Float, Inv, out v.duration);
            if (v.fps <= 0 || v.fps > 240) v.fps = 30;
            return v;
        }

        static string Field(string block, string name)
        {
            var m = Regex.Match(block, "(?m)^" + Regex.Escape(name) + "=(.*?)\r?$");
            return m.Success ? m.Groups[1].Value.Trim() : "";
        }
        static double Rate(string s)
        {
            var p = s.Split('/'); double a, b;
            if (!double.TryParse(p[0], NumberStyles.Float, Inv, out a)) return 0;
            if (p.Length < 2) return a;
            return double.TryParse(p[1], NumberStyles.Float, Inv, out b) && b > 0 ? a / b : 0;
        }

        // The built-in VP8/VP9 decoders of ffmpeg throw transparency away; the libvpx ones keep it.
        static string Decoder(VideoInfo v)
        {
            if (!v.alphaTagged) return "";
            return v.codec == "vp9" ? "-c:v libvpx-vp9 " : v.codec == "vp8" ? "-c:v libvpx " : "";
        }
        // Files that do not say how their colours are stored: HD is bt709, everything else bt601.
        static string InMatrix(VideoInfo v)
        {
            bool unknown = v.colourSpace == "" || v.colourSpace == "unknown";
            return unknown && Math.Min(v.width, v.height) >= 700 ? ":in_color_matrix=bt709" : "";
        }

        /// <summary>Read the file and work out what kind of video it is.</summary>
        public static VideoInfo Analyse(string path, CancellationToken stop = default)
        {
            var v = Probe(path);
            int w = 160, h = Math.Max(16, (int)Math.Round(160.0 * v.height / v.width));
            double step = Math.Max(v.duration, 0.1) / 8;
            // eight frames spread over the video
            byte[] px = RunBytes("ffmpeg", "-v error " + Decoder(v) + "-i " + Q(path) +
                " -vf \"fps=" + N(1 / step) + ",scale=" + w + ":" + h + ":flags=area" + InMatrix(v) + "\" -frames:v 8 -f rawvideo -pix_fmt rgba -", stop);
            int size = w * h * 4, frames = px.Length / size;
            if (frames == 0) throw new InvalidOperationException("The video has no readable frames.");

            v.kind = Classify(px, w, h, frames, v);
            if (v.kind == VideoKind.Normal && v.alphaTagged) v.warnings.Add("The file claims to be transparent but every pixel is solid.");
            if (Math.Max(v.width, v.height) > 4096) v.warnings.Add(v.width + " x " + v.height + " is larger than many phones can show (4096).");
            else if ((long)v.width * v.height > 1920L * 1200) v.warnings.Add(v.width + " x " + v.height + " is larger than a phone screen needs.");
            if (v.kind == VideoKind.Transparent) v.warnings.Add("Transparent " + v.codec.ToUpperInvariant() + " files do not play see-through on every phone.");
            if (v.codec != "h264") v.warnings.Add(v.codec.ToUpperInvariant() + " does not play in every browser.");
            return v;
        }

        static VideoKind Classify(byte[] px, int w, int h, int frames, VideoInfo v)
        {
            int size = w * h * 4;
            if (v.alphaTagged)
            {
                long clear = 0; for (int i = 3; i < frames * size; i += 4) if (px[i] < 245) clear++;
                if (clear > frames * (long)w * h / 200) return VideoKind.Transparent;
            }

            VideoKind split;
            if (IsSplit(px, w, h, frames, out split)) return split;

            // Green / blue screen: most of the picture's border is one saturated screen colour.
            int m = Math.Max(2, w / 28);
            long border = 0, green = 0, blue = 0;
            var pick = new List<int>[2] { new List<int>(), new List<int>() };
            for (int f = 0; f < frames; f++)
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        if (x >= m && x < w - m && y >= m && y < h - m) continue;
                        int i = f * size + (y * w + x) * 4, r = px[i], g = px[i + 1], b = px[i + 2];
                        border++;
                        if (g > 70 && g - Math.Max(r, b) > Math.Max(28, g * 0.24)) { green++; pick[0].Add(i); }
                        else if (b > 70 && b - Math.Max(r, g) > Math.Max(34, b * 0.30)) { blue++; pick[1].Add(i); }
                    }
            bool isGreen = green >= blue; long hit = Math.Max(green, blue);
            if (hit < border * 0.42) return VideoKind.Normal;
            // A real screen is one even colour. Grass, sky and logos vary far more.
            var hits = pick[isGreen ? 0 : 1];
            int kr = Median(hits, px, 0), kg = Median(hits, px, 1), kb = Median(hits, px, 2);
            int near = hits.Count(i => Math.Abs(px[i] - kr) + Math.Abs(px[i + 1] - kg) + Math.Abs(px[i + 2] - kb) < 90);
            if (near < hits.Count * 0.7) return VideoKind.Normal;
            // ... and a bright, saturated one. Navy or forest-green artwork is not a screen.
            int main = isGreen ? kg : kb, gap = main - Math.Max(kr, isGreen ? kb : kg);
            if (main < (isGreen ? 100 : 130) || gap < (isGreen ? 45 : 70)) return VideoKind.Normal;
            v.keyR = (byte)kr; v.keyG = (byte)kg; v.keyB = (byte)kb;
            return isGreen ? VideoKind.GreenScreen : VideoKind.BlueScreen;
        }

        static int Median(List<int> at, byte[] px, int c)
        {
            var hist = new int[256]; foreach (int i in at) hist[px[i + c]]++;
            int half = at.Count / 2, n = 0; for (int k = 0; k < 256; k++) { n += hist[k]; if (n > half) return k; }
            return 255;
        }

        // Colour + mask already in one picture: one half is pure grey with real black AND real
        // white, and the other half is black wherever that mask is black.
        static bool IsSplit(byte[] px, int w, int h, int frames, out VideoKind kind)
        {
            kind = VideoKind.Normal;
            for (int way = 0; way < 2; way++)
            {
                int hw = way == 0 ? w / 2 : w, hh = way == 0 ? h : h / 2;
                long n = 0, grey = 0, dark = 0, light = 0, agree = 0, colour = 0;
                for (int f = 0; f < frames; f++)
                    for (int y = 1; y < hh - 1; y++)
                        for (int x = 1; x < hw - 1; x++)
                        {
                            int i = (f * w * h + y * w + x) * 4, j = (f * w * h + (way == 0 ? y * w + x + hw : (y + hh) * w + x)) * 4;
                            int r = px[j], g = px[j + 1], b = px[j + 2]; n++;
                            if (Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)) < 16) grey++;
                            int cmax = Math.Max(px[i], Math.Max(px[i + 1], px[i + 2]));
                            if (cmax - Math.Min(px[i], Math.Min(px[i + 1], px[i + 2])) > 30) colour++;
                            if (g < 24) { dark++; if (cmax < 40) agree++; }
                            if (g > 225) light++;
                        }
                if (grey > n * 0.985 && dark > n * 0.08 && light > n * 0.04 && dark + light > n * 0.75 && agree > dark * 0.93 && colour > n * 0.02)
                {
                    kind = way == 0 ? VideoKind.SplitSideBySide : VideoKind.SplitStacked;
                    return true;
                }
            }
            return false;
        }

        // ================================================================= remove the screen

        /// <summary>
        /// Turns one RGBA picture into colour x mask (on black) plus the mask.
        /// Colour-difference keying: a pixel's mask is how much of the screen colour is missing
        /// from it, so hair, motion blur and shadows come out partly see-through instead of cut.
        /// </summary>
        public sealed class Keyer
        {
            readonly VideoKind kind; readonly float kr, kg, kb, inv;
            readonly float solidBelow, clearAbove, despill;
            readonly bool limeScreen;

            /// <param name="strength">0..1, how eagerly uneven or shadowed screen is removed. 0.5 suits most.</param>
            public Keyer(VideoInfo v, float strength = 0.5f, float despill = 1f)
            {
                kind = v.kind; kr = v.keyR; kg = v.keyG; kb = v.keyB; this.despill = despill;
                float n = kind == VideoKind.BlueScreen ? kb - Math.Max(kr, kg) : kg - Math.Max(kr, kb);
                inv = 1f / Math.Max(8f, n);
                // A lime screen has a lot of red in it, so fire and gold in front of it turn yellow-green.
                limeScreen = kind == VideoKind.GreenScreen && kr > kg * 0.35f;
                solidBelow = 0.16f - 0.10f * strength;
                clearAbove = 0.98f - 0.42f * strength;
            }

            public void Row(byte[] src, int s, byte[] colour, int c, byte[] mask, int m, int count)
            {
                bool blue = kind == VideoKind.BlueScreen, keyed = blue || kind == VideoKind.GreenScreen;
                for (int i = 0; i < count; i++, s += 4, c += 3, m++)
                {
                    float r = src[s], g = src[s + 1], b = src[s + 2], a;
                    if (keyed)
                    {
                        float other = blue ? Math.Max(r, g) : Math.Max(r, b), extra = (blue ? b : g) - other;
                        float t = (extra * inv - solidBelow) / (clearAbove - solidBelow);
                        t = t < 0 ? 0 : t > 1 ? 1 : t;
                        a = 1 - t;
                        float haze = a < 0.12f ? a / 0.12f : 1f;       // faint leftovers of the screen fade out
                        if (a <= 0.004f) { colour[c] = colour[c + 1] = colour[c + 2] = mask[m] = 0; continue; }
                        // take away the screen's share of this pixel: what is left is subject x mask
                        r -= t * kr; g -= t * kg; b -= t * kb;
                        // and the tint the screen reflected onto the subject
                        // Where the screen shines through (flames, smoke, hair) the limit is stricter:
                        // there a yellow-green pixel is orange fire over green, not something yellow.
                        float mix = t > 0.5f ? 1f : t * 2f;
                        if (blue) { float o = Math.Max(r, g), q = (r + g) * 0.5f; o += (q - o) * mix * 0.8f; if (b > o) b -= (b - o) * despill; }
                        else { float o = Math.Max(r, b), q = (r + b) * 0.5f; o += (q - o) * mix * 0.8f; if (g > o) g -= (g - o) * despill;
                            if (limeScreen && b < r * 0.6f && g > r * 0.8f) g -= (g - r * 0.8f) * 0.7f * despill; }
                        a *= haze; r *= haze; g *= haze; b *= haze;
                        float cap = a * 255f; if (r > cap) r = cap; if (g > cap) g = cap; if (b > cap) b = cap;
                    }
                    else { a = src[s + 3] / 255f; r *= a; g *= a; b *= a; }
                    colour[c] = Clamp(r); colour[c + 1] = Clamp(g); colour[c + 2] = Clamp(b); mask[m] = Clamp(a * 255f);
                }
            }
            static byte Clamp(float v) => v <= 0 ? (byte)0 : v >= 254.5f ? (byte)255 : (byte)(v + 0.5f);
        }

        // ================================================================= convert

        public class ConvertOptions
        {
            /// <summary>Largest allowed short side / long side of the visible picture.</summary>
            public int maxShort = 720, maxLong = 1280;
            /// <summary>x264 quality. Lower = better and bigger. 23 crisp, 26 balanced, 29 light.</summary>
            public int quality = 26;
            public bool keepAudio = true;
            public bool cropToSubject = true;
            public float keyStrength = 0.5f;
            public int maxFps = 30;
        }

        public static ConvertResult Convert(VideoInfo v, string output, ConvertOptions o, Action<float> progress = null, CancellationToken stop = default)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output)));
            string temp = output + ".part.mp4";
            try
            {
                ConvertResult r = v.kind == VideoKind.Normal || v.kind == VideoKind.SplitSideBySide || v.kind == VideoKind.SplitStacked
                    ? Recompress(v, temp, o, progress, stop)
                    : Pack(v, temp, o, progress, stop);
                if (File.Exists(output)) File.Delete(output);
                File.Move(temp, output);
                r.path = output; r.bytes = new FileInfo(output).Length;
                progress?.Invoke(1);
                return r;
            }
            finally { if (File.Exists(temp)) { try { File.Delete(temp); } catch (IOException) { } } }
        }

        static double OutFps(VideoInfo v, ConvertOptions o) => v.fps > o.maxFps + 0.5 ? (v.fps / 2 <= o.maxFps ? v.fps / 2 : o.maxFps) : v.fps;

        static string Encoder(ConvertOptions o, double fps, int w, int h)
        {
            int kbps = (int)Math.Min(4000, Math.Max(700, w * (long)h * 0.0021));
            // H.264 level 4.0 is what every phone's video chip plays: it holds 32768 blocks of earlier pictures.
            int refs = Math.Max(1, Math.Min(5, 32768 / (((w + 15) / 16) * ((h + 15) / 16))));
            return " -c:v libx264 -preset slow -refs " + refs + " -crf " + o.quality + " -maxrate " + kbps + "k -bufsize " + kbps * 2 + "k -profile:v high -pix_fmt yuv420p" +
                   " -g " + (int)Math.Round(fps * 2) + " -colorspace bt709 -color_primaries bt709 -color_trc bt709 -color_range tv -movflags +faststart ";
        }
        static string Audio(VideoInfo v, ConvertOptions o) => v.hasAudio && o.keepAudio ? " -c:a aac -b:a 96k -ac 2 -ar 44100 " : " -an ";

        static void Fit(double w, double h, ConvertOptions o, out double outW, out double outH)
        {
            double k = Math.Min(1, Math.Min(o.maxShort / Math.Min(w, h), o.maxLong / Math.Max(w, h)));
            outW = w * k; outH = h * k;
        }
        static int Even(double v, int step = 2) => Math.Max(step, (int)Math.Round(v / step) * step);

        static ConvertResult Recompress(VideoInfo v, string temp, ConvertOptions o, Action<float> progress, CancellationToken stop)
        {
            bool sbs = v.kind == VideoKind.SplitSideBySide, stacked = v.kind == VideoKind.SplitStacked;
            double w = sbs ? v.width / 2.0 : v.width, h = stacked ? v.height / 2.0 : v.height, ow, oh;
            Fit(w, h, o, out ow, out oh);
            int W = Even(ow), H = Even(oh);
            double fps = OutFps(v, o);
            string args = "-v error -y -progress pipe:1 -i " + Q(v.path) + " -map 0:v:0 -map 0:a:0? -vf \"fps=" + N(fps) + ",scale=" + (sbs ? W * 2 : W) + ":" + (stacked ? H * 2 : H) +
                          ":flags=lanczos:out_color_matrix=bt709:out_range=tv" + InMatrix(v) + ",setsar=1\"" + Audio(v, o) + Encoder(o, fps, sbs ? W * 2 : W, stacked ? H * 2 : H) + Q(temp);
            var err = new StringBuilder();
            using (var p = Start("ffmpeg", args, false, true, err))
            using (stop.Register(() => Kill(p)))
            {
                string line;
                while ((line = p.StandardOutput.ReadLine()) != null)
                {
                    double us; // ffmpeg reports out_time_us in microseconds
                    if (line.StartsWith("out_time_us=") && double.TryParse(line.Substring(12), NumberStyles.Float, Inv, out us) && v.duration > 0)
                        progress?.Invoke((float)Math.Min(0.99, us / 1e6 / v.duration));
                }
                p.WaitForExit(); stop.ThrowIfCancellationRequested();
                if (p.ExitCode != 0) throw new InvalidOperationException("Video conversion failed: " + LastLine(err));
            }
            return new ConvertResult { mode = sbs || stacked ? "packed" : "normal", layout = stacked ? "v" : "h", width = W, height = H };
        }

        // Smallest box that holds the subject in every frame, so no data is spent on empty space.
        static void FindSubject(VideoInfo v, Keyer key, out double x, out double y, out double cw, out double ch, CancellationToken stop)
        {
            int w = 240, h = Even(240.0 * v.height / v.width);
            byte[] px = RunBytes("ffmpeg", "-v error " + Decoder(v) + "-i " + Q(v.path) + " -vf \"fps=" + N(Math.Min(v.fps, 10)) + ",scale=" + w + ":" + h + ":flags=area" + InMatrix(v) + "\" -f rawvideo -pix_fmt rgba -", stop);
            int size = w * h * 4, frames = px.Length / size, x0 = w, x1 = -1, y0 = h, y1 = -1;
            byte[] c = new byte[w * 3], m = new byte[w];
            var cols = new int[w]; var rows = new int[h];
            for (int f = 0; f < frames; f++)
            {
                Array.Clear(cols, 0, w); Array.Clear(rows, 0, h);
                for (int j = 0; j < h; j++) { key.Row(px, f * size + j * w * 4, c, 0, m, 0, w); for (int i = 0; i < w; i++) if (m[i] > 40) { cols[i]++; rows[j]++; } }
                // two or more pixels in a line, so a speck of noise does not widen the box
                for (int i = 0; i < w; i++) if (cols[i] > 1) { x0 = Math.Min(x0, i); x1 = Math.Max(x1, i); }
                for (int j = 0; j < h; j++) if (rows[j] > 1) { y0 = Math.Min(y0, j); y1 = Math.Max(y1, j); }
            }
            if (x1 < x0 || y1 < y0) throw new InvalidOperationException("Nothing is left of this video after removing its background.");
            x0 = Math.Max(0, x0 - 3); y0 = Math.Max(0, y0 - 3); x1 = Math.Min(w - 1, x1 + 3); y1 = Math.Min(h - 1, y1 + 3);
            x = x0 / (double)w; y = y0 / (double)h; cw = (x1 - x0 + 1) / (double)w; ch = (y1 - y0 + 1) / (double)h;
            if (cw > 0.95) { x = 0; cw = 1; }
            if (ch > 0.95) { y = 0; ch = 1; }
        }

        static ConvertResult Pack(VideoInfo v, string temp, ConvertOptions o, Action<float> progress, CancellationToken stop)
        {
            var key = new Keyer(v, o.keyStrength);
            double cx = 0, cy = 0, cw = 1, ch = 1;
            if (o.cropToSubject) FindSubject(v, key, out cx, out cy, out cw, out ch, stop);

            // Exported videos often have a dark or half-mixed line along the frame's edge; against the
            // camera picture that would show, so the outermost two pixels are never used.
            int X = Even(cx * v.width), Y = Even(cy * v.height);          // Even() gives at least 2
            int CW = Math.Min(v.width - 2 - X, Even(cw * v.width)) & ~1, CH = Math.Min(v.height - 2 - Y, Even(ch * v.height)) & ~1;
            // See-through video usually reaches well beyond the print, so it is seen larger than a plain one:
            // a fifth more pixels each way, as long as both halves together stay within Full HD (level 4.0).
            double most = Math.Sqrt(8000 * 256 / 2.0 / ((double)CW * CH));
            double ow, oh; Fit(CW, CH, new ConvertOptions { maxShort = o.maxShort * 6 / 5, maxLong = o.maxLong * 6 / 5 }, out ow, out oh);
            if (ow > CW * most) { ow = CW * most; oh = CH * most; }
            // Put the halves along the short direction, so neither side gets long, and start the
            // mask on a compression-block boundary, so colour cannot leak into it.
            bool side = oh >= ow;
            int W = Even(ow, side ? 16 : 2), H = Even(oh, side ? 2 : 16), n = W * H;
            int fullW = side ? W * 2 : W, fullH = side ? H : H * 2;
            double fps = OutFps(v, o);

            string read = "-v error " + Decoder(v) + "-i " + Q(v.path) + " -map 0:v:0 -vf \"fps=" + N(fps) + ",crop=" + CW + ":" + CH + ":" + X + ":" + Y +
                          ",scale=" + W + ":" + H + ":flags=lanczos+accurate_rnd+full_chroma_int+full_chroma_inp" + InMatrix(v) + "\" -f rawvideo -pix_fmt rgba -";
            string write = "-v error -y -f rawvideo -pix_fmt rgb24 -s " + fullW + "x" + fullH + " -r " + N(fps) + " -i - " +
                           (v.hasAudio && o.keepAudio ? "-i " + Q(v.path) + " -map 0:v:0 -map 1:a:0 -shortest " : "") +
                           "-vf \"scale=out_color_matrix=bt709:out_range=tv:flags=accurate_rnd+full_chroma_int,setsar=1\"" + Audio(v, o) + Encoder(o, fps, fullW, fullH) + Q(temp);

            var e1 = new StringBuilder(); var e2 = new StringBuilder();
            using (var dec = Start("ffmpeg", read, false, true, e1))
            using (var enc = Start("ffmpeg", write, true, false, e2))
            using (stop.Register(() => { Kill(dec); Kill(enc); }))
            {
                byte[] src = new byte[n * 4], dst = new byte[fullW * fullH * 3], mask = new byte[n];
                int stride = fullW * 3, frame = 0, total = Math.Max(1, (int)(v.duration * fps));
                Stream input = dec.StandardOutput.BaseStream, sink = enc.StandardInput.BaseStream;
                try
                {
                    while (ReadFully(input, src) == src.Length)
                    {
                        stop.ThrowIfCancellationRequested();
                        Parallel.For(0, H, j =>
                        {
                            key.Row(src, j * W * 4, dst, j * stride, mask, j * W, W);
                            int d = side ? j * stride + W * 3 : (j + H) * stride;
                            for (int i = 0, m = j * W; i < W; i++, m++, d += 3) dst[d] = dst[d + 1] = dst[d + 2] = mask[m];
                        });
                        sink.Write(dst, 0, dst.Length);
                        frame++;     // outside the call below: that is skipped when nobody listens
                        progress?.Invoke(Math.Min(0.98f, frame / (float)total));
                    }
                    sink.Flush();
                }
                catch (IOException) { /* the encoder stopped: its own message below says why */ }
                try { enc.StandardInput.Close(); } catch (IOException) { }
                dec.WaitForExit(); enc.WaitForExit(); stop.ThrowIfCancellationRequested();
                if (enc.ExitCode != 0) throw new InvalidOperationException("Video conversion failed: " + LastLine(e2));
                if (frame == 0) throw new InvalidOperationException("The video could not be read: " + LastLine(e1));
            }
            return new ConvertResult
            {
                mode = "packed", layout = side ? "h" : "v", width = W, height = H,
                cropX = X / (double)v.width, cropY = Y / (double)v.height, cropW = CW / (double)v.width, cropH = CH / (double)v.height
            };
        }

        // ================================================================= pictures

        public static void ImageSize(string path, out int w, out int h) { var p = Probe(path); w = p.width; h = p.height; }

        /// <summary>Resized JPEG of a picture.</summary>
        public static void SaveJpeg(string source, string output, int longSide, int quality = 4)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output)));
            RunBytes("ffmpeg", "-v error -y -i " + Q(source) + " -frames:v 1 -vf \"scale='if(gt(iw,ih),min(iw," + longSide + "),-2)':'if(gt(iw,ih),-2,min(ih," + longSide + "))':flags=lanczos\" -pix_fmt yuvj420p -q:v " + quality + " " + Q(output));
        }

        /// <summary>One frame of a video as a PNG, for previews. Packed videos can be shown composed on grey.</summary>
        public static void SaveFrame(string video, string output, double at, int longSide)
        {
            var v = Probe(video);
            RunBytes("ffmpeg", "-v error -y " + Decoder(v) + "-ss " + N(Math.Max(0, at)) + " -i " + Q(video) + " -frames:v 1 -vf \"scale='if(gt(iw,ih),min(iw," + longSide + "),-2)':'if(gt(iw,ih),-2,min(ih," + longSide + "))'\" " + Q(output));
        }

        /// <summary>Where a video belongs on its poster, in poster widths; (0,0) = middle of the poster, y up.</summary>
        [Serializable]
        public class Placement
        {
            public float x, y, width = 1, height = 1;
            /// <summary>True when artwork inside the video was recognised on the poster and lined up with it.</summary>
            public bool matched;
            /// <summary>-1..1, likeness of the two pictures at that place.</summary>
            public float score;
        }

        /// <summary>
        /// Many AR videos start with a copy of the printed design. This finds that copy, so the video
        /// sits exactly over the print. Without one, the video is centred at the poster's width.
        /// </summary>
        public static Placement FindPlacement(string poster, ConvertResult video, CancellationToken stop = default)
        {
            int iw, ih; ImageSize(poster, out iw, out ih);
            double pa = ih / (double)iw, va = video.height / (double)video.width;
            // whole-poster videos: same shape within 3 %
            var plain = new Placement { width = 1, height = (float)va };
            if (video.mode == "normal" && Math.Abs(va / pa - 1) < 0.03) plain.height = (float)pa;
            else if (va > pa * 1.6) { plain.height = (float)(pa * 1.6); plain.width = (float)(plain.height / va); }

            const int PW = 128;                                  // poster width while matching
            int PH = Math.Max(8, (int)Math.Round(PW * pa));
            float[][] P = Pyramid(ToFloat(RunBytes("ffmpeg", "-v error -i " + Q(poster) + " -frames:v 1 -vf \"scale=" + PW + ":" + PH + ":flags=area\" -f rawvideo -pix_fmt gray -", stop)), PW, PH, 3);

            bool packed = video.mode == "packed", side = video.layout != "v";
            int VW = 128, VH = Math.Max(8, (int)Math.Round(VW * va));
            int bestMoment = 0; Placement best = null; double bestS = 0.62;           // below this it is chance
            int row = packed && side ? VW * 2 : VW, rows = packed && !side ? VH * 2 : VH;
            // one ffmpeg call for all moments: starting it is what takes the time
            byte[] all = RunBytes("ffmpeg", "-v error -t 3.2 -i " + Q(video.path) + " -vf \"fps=2:round=up,scale=" + row + ":" + rows + ":flags=area\" -f rawvideo -pix_fmt gray -", stop);
            foreach (int moment in new[] { 0, 1, 3, 6 })
            {
                int from = moment * row * rows;
                if (from + row * rows > all.Length) break;
                var px = new byte[row * rows]; Buffer.BlockCopy(all, from, px, 0, px.Length);
                var g = new float[VW * VH]; var m = new float[VW * VH];
                for (int y = 0; y < VH; y++) for (int x = 0; x < VW; x++)
                {
                    int i = y * VW + x; g[i] = px[y * row + x];
                    m[i] = !packed ? 1 : px[side ? y * row + x + VW : (y + VH) * row + x] > 235 ? 1 : 0;
                }
                double s, k, ox, oy;
                if (!Match(P, PW, PH, g, m, VW, VH, out s, out k, out ox, out oy, stop) || s <= bestS) continue;
                bestS = s; bestMoment = moment;
                // k = video pixels per poster pixel at equal widths; ox,oy = poster corner inside the video
                double w = 1 / k * VW / PW;
                double cx = (VW / 2.0 - ox) / k / PW - 0.5, cy = PH / 2.0 / PW - (VH / 2.0 - oy) / k / PW;
                best = new Placement { width = (float)w, height = (float)(w * va), x = (float)cx, y = (float)cy, matched = true, score = (float)s };
                if (s > 0.7) break;
            }
            if (best == null) return plain;
            LineUp(poster, video, bestMoment, best, pa, va, stop);
            return best;
        }

        /// <summary>
        /// The search above uses pictures 128 pixels wide, where being a few percent too small hardly shows.
        /// This lines up the fine detail (lettering, lines), so the video covers the print exactly.
        /// </summary>
        static void LineUp(string poster, ConvertResult video, int moment, Placement z, double pa, double va, CancellationToken stop)
        {
            const int PW = 384;
            int PH = (int)Math.Round(PW * pa), VW = Even(Math.Max(96, Math.Min(1200, PW * z.width))), VH = Even(VW * va);
            bool packed = video.mode == "packed", side = video.layout != "v";
            int row = packed && side ? VW * 2 : VW, rows = packed && !side ? VH * 2 : VH;
            var P = Detail(ToFloat(RunBytes("ffmpeg", "-v error -i " + Q(poster) + " -frames:v 1 -vf \"scale=" + PW + ":" + PH + ":flags=area\" -f rawvideo -pix_fmt gray -", stop)), PW, PH, null);
            byte[] all = RunBytes("ffmpeg", "-v error -t 3.2 -i " + Q(video.path) + " -vf \"fps=2:round=up,scale=" + row + ":" + rows + ":flags=area\" -frames:v " + (moment + 1) + " -f rawvideo -pix_fmt gray -", stop);
            int from = moment * row * rows; if (from + row * rows > all.Length) return;
            var g = new float[VW * VH]; var m = new float[VW * VH];
            for (int y = 0; y < VH; y++) for (int x = 0; x < VW; x++)
            {
                int i = y * VW + x; g[i] = all[from + y * row + x];
                m[i] = !packed ? 1 : all[from + (side ? y * row + x + VW : (y + VH) * row + x)] > 235 ? 1 : 0;
            }
            g = Detail(g, VW, VH, m);

            // place = size k (video pixels per poster pixel) and where the poster's middle lies in the video
            double k0 = VW / (PW * (double)z.width), qx0 = VW / 2.0 - z.x * PW * k0, qy0 = VH / 2.0 + z.y * PW * k0;
            Func<double, double, double, int, double> like = (k, qx, qy, step) => AlikeInTiles(P, PW, PH, g, m, VW, VH, k, qx - PW * k / 2, qy - PH * k / 2, step);
            double before = like(k0, qx0, qy0, 1), bs = -1, bk = k0, bx = qx0, by = qy0; object gate = new object();
            Parallel.For(-16, 17, n =>
            {
                double k = k0 * (1 + n * 0.005), c = -1, cx = 0, cy = 0;
                for (int dy = -14; dy <= 14; dy += 2) for (int dx = -14; dx <= 14; dx += 2)
                {
                    double v = like(k, qx0 + dx, qy0 + dy, 3);
                    if (v > c) { c = v; cx = qx0 + dx; cy = qy0 + dy; }
                }
                lock (gate) if (c > bs) { bs = c; bk = k; bx = cx; by = cy; }
            });
            stop.ThrowIfCancellationRequested();
            if (bs < 0) return;
            bs = like(bk, bx, by, 1);
            for (double d = 1; d > 0.05;)
            {
                bool up = false; double dk = d * 2 / PW;
                foreach (var t in new[] { new[] { d, 0, 0 }, new[] { -d, 0, 0 }, new[] { 0, d, 0 }, new[] { 0, -d, 0 }, new[] { 0, 0, dk }, new[] { 0, 0, -dk } })
                {
                    double v = like(bk * (1 + t[2]), bx + t[0], by + t[1], 1);
                    if (v > bs) { bs = v; bx += t[0]; by += t[1]; bk *= 1 + t[2]; up = true; }
                }
                if (!up) d *= 0.5;
            }
            if (bs < before * 1.05 + 0.01) return;           // no clearer detail to go by: keep the first answer
            z.width = (float)(VW / bk / PW); z.height = (float)(z.width * va);
            z.x = (float)((VW / 2.0 - bx) / bk / PW); z.y = (float)((by - VH / 2.0) / bk / PW);
        }

        // Like Alike, but tile by tile. A QR code that is only on the print, or a flame that is only in the
        // video, spoils its own tiles and not the whole answer.
        static double AlikeInTiles(float[] P, int pw, int ph, float[] g, float[] m, int vw, int vh, double k, double ox, double oy, int step)
        {
            const int T = 32; double sum = 0; int tiles = 0, all = 0;
            for (int ty = 0; ty + T <= ph; ty += T) for (int tx = 0; tx + T <= pw; tx += T)
            {
                double a = 0, b = 0, aa = 0, bb = 0, ab = 0; int n = 0, seen = 0; all++;
                for (int y = ty + step / 2; y < ty + T; y += step) for (int x = tx + step / 2; x < tx + T; x += step)
                {
                    seen++;
                    double u = ox + (x + 0.5) * k - 0.5, v = oy + (y + 0.5) * k - 0.5;
                    if (u < 0 || v < 0 || u >= vw - 1 || v >= vh - 1) continue;
                    int i = (int)v * vw + (int)u; double fx = u - (int)u, fy = v - (int)v;
                    if (m[i] < 0.5f) continue;
                    double p = P[y * pw + x], q = (g[i] * (1 - fx) + g[i + 1] * fx) * (1 - fy) + (g[i + vw] * (1 - fx) + g[i + vw + 1] * fx) * fy;
                    n++; a += p; b += q; aa += p * p; bb += q * q; ab += p * q;
                }
                if (n < seen * 0.7) continue;
                tiles++;
                double sa = aa / n - a * a / n / n, sb = bb / n - b * b / n / n;
                if (sa > 60 && sb > 60) sum += Math.Max(0, (ab / n - a * b / n / n) / Math.Sqrt(sa * sb));
            }
            return tiles < all * 0.35 ? -1 : sum / tiles;
        }

        // A picture without its broad light and dark, so lines and letters decide. Where the mask m ends
        // nearby there is no true detail; those places are taken out of the mask.
        static float[] Detail(float[] a, int w, int h, float[] m)
        {
            const int R = 7; var soft = Blur(Blur(a, w, h, R), w, h, R); var o = new float[a.Length];
            for (int i = 0; i < a.Length; i++) o[i] = (a[i] - soft[i]) * 3;
            if (m != null) { var near = Blur(m, w, h, R); for (int i = 0; i < m.Length; i++) if (near[i] < 0.98f) m[i] = 0; }
            return o;
        }
        static float[] Blur(float[] a, int w, int h, int r)
        {
            var t = new float[a.Length]; var o = new float[a.Length];
            for (int y = 0; y < h; y++)
            {
                double s = 0; for (int x = -r; x <= r; x++) s += a[y * w + Math.Max(0, Math.Min(w - 1, x))];
                for (int x = 0; x < w; x++) { t[y * w + x] = (float)(s / (2 * r + 1)); s += a[y * w + Math.Min(w - 1, x + r + 1)] - a[y * w + Math.Max(0, x - r)]; }
            }
            for (int x = 0; x < w; x++)
            {
                double s = 0; for (int y = -r; y <= r; y++) s += t[Math.Max(0, Math.Min(h - 1, y)) * w + x];
                for (int y = 0; y < h; y++) { o[y * w + x] = (float)(s / (2 * r + 1)); s += t[Math.Min(h - 1, y + r + 1) * w + x] - t[Math.Max(0, y - r) * w + x]; }
            }
            return o;
        }

        static float[] ToFloat(byte[] b) { var f = new float[b.Length]; for (int i = 0; i < b.Length; i++) f[i] = b[i]; return f; }
        static float[][] Pyramid(float[] a, int w, int h, int levels)
        {
            var p = new float[levels][]; p[0] = a;
            for (int l = 1; l < levels; l++) p[l] = Half(p[l - 1], w >> (l - 1), h >> (l - 1));
            return p;
        }
        static float[] Half(float[] a, int w, int h)
        {
            int W = w / 2, H = h / 2; var o = new float[W * H];
            for (int y = 0; y < H; y++) for (int x = 0; x < W; x++) { int i = y * 2 * w + x * 2; o[y * W + x] = (a[i] + a[i + 1] + a[i + w] + a[i + w + 1]) / 4; }
            return o;
        }

        // Likeness of the poster and the video with the poster's corner at (ox,oy) and k video px per poster px.
        static double Alike(float[] P, int pw, int ph, float[] g, float[] m, int vw, int vh, double k, double ox, double oy, int step)
        {
            double n = 0, a = 0, b = 0, aa = 0, bb = 0, ab = 0; int seen = 0;
            for (int y = step / 2; y < ph; y += step)
                for (int x = step / 2; x < pw; x += step)
                {
                    seen++;
                    double u = ox + (x + 0.5) * k - 0.5, v = oy + (y + 0.5) * k - 0.5;
                    if (u < 0 || v < 0 || u >= vw - 1 || v >= vh - 1) continue;
                    int i = (int)v * vw + (int)u; double fx = u - (int)u, fy = v - (int)v;
                    if (m[i] * m[i + 1] * m[i + vw] * m[i + vw + 1] < 0.5f) continue;
                    double p = P[y * pw + x], q = (g[i] * (1 - fx) + g[i + 1] * fx) * (1 - fy) + (g[i + vw] * (1 - fx) + g[i + vw + 1] * fx) * fy;
                    n++; a += p; b += q; aa += p * p; bb += q * q; ab += p * q;
                }
            if (n < seen * 0.45) return -1;                       // too little in common to mean anything
            double sa = aa / n - a * a / n / n, sb = bb / n - b * b / n / n;
            if (sa < 30 || sb < 30) return -1;
            return (ab / n - a * b / n / n) / Math.Sqrt(sa * sb) * (0.94 + 0.06 * n / seen);
        }

        static bool Match(float[][] P, int pw, int ph, float[] g0, float[] m0, int vw, int vh, out double score, out double k, out double ox, out double oy, CancellationToken stop)
        {
            score = -1; k = 1; ox = oy = 0;
            var G = Pyramid(g0, vw, vh, 3); var M = Pyramid(m0, vw, vh, 3);
            // 1. every size and place, on quarter-size pictures
            int L = 2, w = pw >> L, h = ph >> L, W = vw >> L, H = vh >> L;
            var top = new List<double[]>(); object gate = new object();
            var sizes = new List<double>(); for (double s = 0.30; s < 2.6; s *= 1.06) sizes.Add(s);
            Parallel.ForEach(sizes, s =>
            {
                double b = -1, bx = 0, by = 0;
                for (double y = -h * s * 0.55; y < H - h * s * 0.45; y += 1)
                    for (double x = -w * s * 0.55; x < W - w * s * 0.45; x += 1)
                    {
                        double c = Alike(P[L], w, h, G[L], M[L], W, H, s, x, y, 2);
                        if (c > b) { b = c; bx = x; by = y; }
                    }
                lock (gate) top.Add(new[] { b, s, bx, by });
            });
            stop.ThrowIfCancellationRequested();
            top.Sort((p, q) => q[0].CompareTo(p[0]));
            // 2. walk the best few uphill, at rising detail
            foreach (var t in top.Take(8))
            {
                if (t[0] < 0.3) break;
                double s = t[1], x = t[2], y = t[3], c = -1;
                for (int l = 2; l >= 0; l--)
                {
                    if (l < 2) { x *= 2; y *= 2; }
                    int lw = pw >> l, lh = ph >> l, LW = vw >> l, LH = vh >> l;
                    c = Alike(P[l], lw, lh, G[l], M[l], LW, LH, s, x, y, 1);
                    for (double d = l == 2 ? 0.6 : 1.0; d > (l == 0 ? 0.04 : 0.2); )
                    {
                        double ds = d * 1.5 / lw; bool up = false;
                        for (int dir = 0; dir < 6; dir++)
                        {
                            double s2 = s, x2 = x, y2 = y;
                            if (dir == 0) x2 += d; else if (dir == 1) x2 -= d; else if (dir == 2) y2 += d; else if (dir == 3) y2 -= d;
                            else { s2 = s * (dir == 4 ? 1 + ds : 1 - ds); x2 += (s - s2) * lw / 2; y2 += (s - s2) * lh / 2; }   // grow around the middle
                            double c2 = Alike(P[l], lw, lh, G[l], M[l], LW, LH, s2, x2, y2, 1);
                            if (c2 > c) { c = c2; s = s2; x = x2; y = y2; up = true; }
                        }
                        if (!up) d *= 0.5;
                    }
                }
                if (c > score) { score = c; k = s; ox = x; oy = y; }
            }
            return score > 0;
        }

        public class TargetScore
        {
            /// <summary>0..5</summary>
            public float stars;
            public string advice = "";
        }

        /// <summary>How well a printed picture can be tracked: strong corners, spread over the whole picture.</summary>
        public static TargetScore ScoreTarget(string image)
        {
            int w, h; ImageSize(image, out w, out h);
            double k = 400.0 / Math.Max(w, h); int W = Even(w * k), H = Even(h * k);
            byte[] g = RunBytes("ffmpeg", "-v error -i " + Q(image) + " -frames:v 1 -vf \"scale=" + W + ":" + H + ":flags=area\" -f rawvideo -pix_fmt gray -");
            const int G = 8; var best = new int[G * G]; int strong = 0;
            for (int y = 6; y < H - 6; y += 2)
                for (int x = 6; x < W - 6; x += 2)
                {
                    double xx = 0, yy = 0, xy = 0;
                    for (int j = -3; j <= 3; j++) for (int i = -3; i <= 3; i++)
                    {
                        int p = (y + j) * W + x + i; double a = g[p + 1] - g[p - 1], b = g[p + W] - g[p - W]; xx += a * a; yy += b * b; xy += a * b;
                    }
                    double l = (xx + yy) / 2 - Math.Sqrt((xx - yy) * (xx - yy) / 4 + xy * xy);
                    if (l < 9000) continue;
                    strong++; best[y * G / H * G + x * G / W]++;
                }
            int cells = best.Count(c => c >= 3); double spread = cells / (double)(G * G), dens = Math.Min(1, strong / (W * H / 4.0) / 0.10);
            var s = new TargetScore { stars = (float)Math.Round(Math.Min(5, 5.4 * (0.72 * Math.Min(1, spread / 0.62) + 0.28 * dens)) * 2) / 2f };
            if (Math.Max(w, h) < 480) s.advice = "The picture is small. Use one at least 800 pixels long. ";
            if (s.stars >= 4) s.advice += "Tracks very well.";
            else if (s.stars >= 2.5) s.advice += "Should track. More detail near the edges would make it steadier.";
            else s.advice += "Too plain to track reliably. Add text, pictures or patterns with strong contrast across the whole design.";
            return s;
        }
    }
}
