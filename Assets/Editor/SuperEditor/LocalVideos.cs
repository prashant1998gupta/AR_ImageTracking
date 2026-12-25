using System.IO;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace Arrise.SuperEditor
{
    /// <summary>
    /// Videos made by the Super Editor travel with the build: a scene that names "videos/x.mp4" gets
    /// ARVideos/x.mp4 copied next to index.html. Same address as the page, so no CDN and no CORS setup.
    /// Only the scenes in this build are looked at.
    /// </summary>
    public class LocalVideos : IPostprocessBuildWithReport
    {
        public const string UrlPrefix = "videos/";
        public int callbackOrder => 110;

        public void OnPostprocessBuild(BuildReport report)
        {
            if (report.summary.platform != BuildTarget.WebGL) return;
            foreach (EditorBuildSettingsScene s in EditorBuildSettings.scenes)
            {
                if (!s.enabled || !File.Exists(s.path)) continue;
                foreach (Match m in Regex.Matches(File.ReadAllText(s.path), @"(?m)^\s*cdnVideoUrl:\s*['""]?" + UrlPrefix + @"([^/\\'""\r\n]+?)['""]?\s*$"))
                {
                    string name = m.Groups[1].Value, from = SuperBuilder.VideoFolder + "/" + name, to = report.summary.outputPath + "/" + UrlPrefix + name;
                    if (!File.Exists(from))
                    {
                        Debug.LogError("[Super Editor] " + s.path + " plays " + name + ", but " + from + " is missing. Create the campaign again in the Super Editor.");
                        continue;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(to));
                    File.Copy(from, to, true);
                    Debug.Log("[Super Editor] Video added to the build: " + UrlPrefix + name);
                }
            }
        }
    }
}
