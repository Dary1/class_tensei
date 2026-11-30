using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace Tensei.Cabinet.Editor
{
    /// <summary>Batch-mode build entry points (50-unity-client §10).</summary>
    public static class Ci
    {
        static string Arg(string name, string def)
        {
            var a = Environment.GetCommandLineArgs();
            for (int i = 0; i + 1 < a.Length; i++) if (a[i] == name) return a[i + 1];
            return def;
        }

        /// <summary>-executeMethod Tensei.Cabinet.Editor.Ci.HashCheck -tenseiBundles &lt;dir&gt; -tenseiOut &lt;json&gt; —
        /// the golden determinism run inside the editor (Unity Mono), same code path as the player's --tensei-hashcheck.</summary>
        public static void HashCheck()
        {
            int code = Tensei.Cabinet.App.Boot.RunHashCheck(Arg("-tenseiBundles", "../tests/golden/bundles"), Arg("-tenseiOut", "Artifacts/hashcheck-editor.json"));
            EditorApplication.Exit(code);
        }

        /// <summary>-executeMethod Tensei.Cabinet.Editor.Ci.BuildLinux [-tenseiOut Builds/Linux] [-tenseiDev]</summary>
        public static void BuildLinux()
        {
            ProjectSetup.Run();
            string outDir = Arg("-tenseiOut", "Builds/Linux");
            Directory.CreateDirectory(outDir);
            var opts = new BuildPlayerOptions
            {
                scenes = new[] { ProjectSetup.CabinetScene },
                locationPathName = Path.Combine(outDir, "Tensei.x86_64"),
                target = BuildTarget.StandaloneLinux64,
                subtarget = (int)StandaloneBuildSubtarget.Player,
                options = Array.IndexOf(Environment.GetCommandLineArgs(), "-tenseiDev") >= 0 ? BuildOptions.Development : BuildOptions.None,
            };
            var report = BuildPipeline.BuildPlayer(opts);
            var s = report.summary;
            Debug.Log($"[tensei] build {s.result} size {s.totalSize / (1024 * 1024)} MB errors {s.totalErrors} time {s.totalTime}");
            if (s.result != BuildResult.Succeeded) EditorApplication.Exit(2);
        }
    }
}
