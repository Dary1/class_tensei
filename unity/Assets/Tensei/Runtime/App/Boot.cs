using System;
using System.IO;
using Newtonsoft.Json.Linq;
using Tensei.Cabinet.Sim;
using UnityEngine;

namespace Tensei.Cabinet.App
{
    /// <summary>Headless entry points that run before any scene: <c>--tensei-hashcheck</c> (Mono vs CoreCLR
    /// determinism, 50-unity-client §10).</summary>
    public static class Boot
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void BeforeScene()
        {
            if (Application.isEditor) return;
            var args = AppArgs.FromEnvironment();
            if (string.IsNullOrEmpty(args.HashCheck)) return;
            int code = RunHashCheck(args.HashCheck, args.HashOut, args.FramesOut);
            Application.Quit(code);
        }

        /// <summary>Runs every bundle (file or directory of *.json) to the end and prints
        /// <c>TENSEI_HASH &lt;file&gt; &lt;final_hash&gt; &lt;outcome&gt; &lt;end_tick&gt;</c>. Returns 0 if all ran.</summary>
        public static int RunHashCheck(string path, string outPath, string framesOut = null)
        {
            var results = new JArray();
            int failures = 0;
            string[] files = Directory.Exists(path) ? Directory.GetFiles(path, "*.json") : new[] { path };
            Array.Sort(files, StringComparer.Ordinal);
            foreach (var f in files)
            {
                try
                {
                    string json = File.ReadAllText(f);
                    var b = JObject.Parse(json);
                    if (b["bundle_version"] == null) continue; // expected.json etc.
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var v = SimFactory.RunToEnd(json, b);
                    sw.Stop();
                    Console.WriteLine($"TENSEI_HASH {Path.GetFileName(f)} {v.FinalHash} {v.Outcome} {v.EndTick} {sw.ElapsedMilliseconds}ms");
                    results.Add(new JObject
                    {
                        ["file"] = Path.GetFileName(f), ["final_hash"] = v.FinalHash, ["outcome"] = v.Outcome, ["end_tick"] = v.EndTick,
                        ["checkpoints"] = new JArray(v.Checkpoints), ["ms"] = sw.ElapsedMilliseconds,
                    });
                    if (!string.IsNullOrEmpty(framesOut))
                    {
                        Directory.CreateDirectory(framesOut);
                        var ids = new System.Collections.Generic.List<string>();
                        foreach (var u in (JArray)b["units"]) ids.Add((string)u["id"]);
                        using (var sim = SimFactory.Create(json, b))
                            File.WriteAllText(Path.Combine(framesOut, $"frames_{(string)b["stage"]["id"]}.json"),
                                FramesWriter.Record(sim, ids, (int?)b["wave_id"] ?? 0).ToString(Newtonsoft.Json.Formatting.None));
                    }
                }
                catch (Exception e)
                {
                    failures++;
                    Console.WriteLine($"TENSEI_HASH_ERROR {Path.GetFileName(f)} {e.GetType().Name}: {e.Message}");
                    results.Add(new JObject { ["file"] = Path.GetFileName(f), ["error"] = e.Message });
                }
            }
            if (!string.IsNullOrEmpty(outPath))
                File.WriteAllText(outPath, new JObject
                {
                    ["runtime"] = "unity-mono " + Application.unityVersion, ["sim"] = SimFactory.UsesCore ? "core" : "stub",
                    ["library_hash"] = SimFactory.LibraryHash, ["results"] = results,
                }.ToString());
            return failures == 0 ? 0 : 3;
        }
    }
}
