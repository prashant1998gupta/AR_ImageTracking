using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;

namespace Arrise.SuperEditor
{
    /// <summary>
    /// A small web server for this computer only (localhost), so a finished page can be tried with the
    /// webcam. Browsers allow the camera on localhost without https.
    /// </summary>
    public static class LocalPreview
    {
        static HttpListener listener;
        static readonly Dictionary<string, string> Types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { ".html", "text/html; charset=utf-8" }, { ".js", "text/javascript" }, { ".css", "text/css" }, { ".json", "application/json" }, { ".jpg", "image/jpeg" },
            { ".png", "image/png" }, { ".mp4", "video/mp4" }, { ".webm", "video/webm" }, { ".wasm", "application/wasm" }, { ".svg", "image/svg+xml" },
        };

        public static string Folder { get; private set; }
        public static string Url { get; private set; }

        /// <returns>The address to open.</returns>
        public static string Start(string folder)
        {
            Stop();
            Exception last = null;
            for (int port = 8790; port < 8810; port++)
            {
                var l = new HttpListener(); l.Prefixes.Add("http://localhost:" + port + "/");
                try { l.Start(); } catch (Exception e) when (e is HttpListenerException || e is System.Net.Sockets.SocketException) { last = e; continue; }
                listener = l; Folder = Path.GetFullPath(folder); Url = "http://localhost:" + port + "/";
                new Thread(() => Loop(l)) { IsBackground = true, Name = "AR page preview" }.Start();
                return Url;
            }
            throw new InvalidOperationException("The preview could not start: " + (last != null ? last.Message : "no free port"));
        }

        public static void Stop()
        {
            var l = listener; listener = null; Url = null;
            if (l != null) { try { l.Close(); } catch (ObjectDisposedException) { } }
        }

        static void Loop(HttpListener l)
        {
            while (l.IsListening)
            {
                HttpListenerContext c;
                try { c = l.GetContext(); } catch (Exception) { return; }      // stopped
                ThreadPool.QueueUserWorkItem(_ => { try { Answer(c); } catch (Exception) { /* the browser closed the connection */ } finally { try { c.Response.Close(); } catch (Exception) { } } });
            }
        }

        static void Answer(HttpListenerContext c)
        {
            string path = Uri.UnescapeDataString(c.Request.Url.AbsolutePath).TrimStart('/');
            if (path.Length == 0 || path.EndsWith("/")) path += "index.html";
            string file = Path.GetFullPath(Path.Combine(Folder, path));
            // nothing outside the page's own folder is ever served
            if (!file.StartsWith(Folder.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(file)) { c.Response.StatusCode = 404; return; }

            string type; c.Response.ContentType = Types.TryGetValue(Path.GetExtension(file), out type) ? type : "application/octet-stream";
            c.Response.AddHeader("Accept-Ranges", "bytes"); c.Response.AddHeader("Cache-Control", "no-store");
            using (var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                long from = 0, to = f.Length - 1;
                Match m = Regex.Match(c.Request.Headers["Range"] ?? "", @"^bytes=(\d+)-(\d*)$");
                if (m.Success)
                {
                    from = long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                    if (m.Groups[2].Length > 0) to = Math.Min(to, long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));
                    if (from > to) { c.Response.StatusCode = 416; return; }
                    c.Response.StatusCode = 206; c.Response.AddHeader("Content-Range", "bytes " + from + "-" + to + "/" + f.Length);
                }
                c.Response.ContentLength64 = to - from + 1;
                if (c.Request.HttpMethod == "HEAD") return;
                f.Position = from; var buf = new byte[65536]; long left = to - from + 1; int n;
                while (left > 0 && (n = f.Read(buf, 0, (int)Math.Min(buf.Length, left))) > 0) { c.Response.OutputStream.Write(buf, 0, n); left -= n; }
            }
        }
    }
}
