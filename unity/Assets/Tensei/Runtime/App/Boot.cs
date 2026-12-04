using System;
using System.IO;
using Newtonsoft.Json.Linq;
using Tensei.Cabinet.Sim;
using UnityEngine;

namespace Tensei.Cabinet.App
{
    /// <summary>Headless entry points that run before any scene: <c>--tensei-hashcheck</c> (Mono vs CoreCLR
    /// determinism, 50-unity-client §10) and <c>--tensei-luaprobe</c> (Lua number/text probe, REQ-0031).</summary>
    public static class Boot
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void BeforeScene()
        {
            if (Application.isEditor) return;
            var args = AppArgs.FromEnvironment();
            if (!string.IsNullOrEmpty(args.LuaProbe))
            {
                int pc = RunLuaProbe(args.LuaProbe, args.LuaProbeOut);
                Console.Out.Flush();
                HeadlessExit.Request(pc);
                return;
            }
            if (string.IsNullOrEmpty(args.HashCheck)) return;
            int code = RunHashCheck(args.HashCheck, args.HashOut, args.FramesOut);
            Console.Out.Flush();
            HeadlessExit.Request(code);   // not Application.Quit here: see HeadlessExit (REQ-0023)
        }

        /// <summary>Runs the Lua number/text probe (tests/lua_probe) in this runtime's student sandbox, writes the results to
        /// <paramref name="outPath"/> and compares them with expected.tsv: 0 = identical, 6 = differences, 4 = no core.</summary>
        public static int RunLuaProbe(string dir, string outPath)
        {
            try
            {
                System.Collections.Generic.List<string> diffs;
                string actual = SimFactory.LuaProbe(dir, out diffs);
                if (actual == null) { Console.WriteLine("TENSEI_LUAPROBE no core"); return 4; }
                if (!string.IsNullOrEmpty(outPath)) File.WriteAllText(outPath, actual);
                Console.WriteLine($"TENSEI_LUAPROBE {actual.Split('\n').Length - 1} cases, {diffs.Count} differ from expected.tsv");
                for (int i = 0; i < diffs.Count && i < 20; i++) Console.WriteLine("TENSEI_LUAPROBE_DIFF " + diffs[i]);
                return diffs.Count == 0 ? 0 : 6;
            }
            catch (Exception e) { Console.WriteLine("TENSEI_LUAPROBE_ERROR " + e.GetType().Name + ": " + e.Message); return 5; }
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
                        ["checkpoints"] = new JArray(v.Checkpoints), ["ms"] = sw.ElapsedMilliseconds, ["text_digest"] = v.TextDigest,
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

    /// <summary>
    /// Ends a headless run (hashcheck, avatar bake) with an exit code, from a normal <c>Update</c> a few frames after
    /// the first scene has loaded. REQ-0023: calling <c>Application.Quit</c> inside the <c>BeforeSceneLoad</c> hook —
    /// before the first scene and the engine's start-up work have finished — made the Linux player crash in its exit
    /// path in about half of the runs (SIGSEGV on a native engine thread that Mono did not know any more, "Thread …
    /// may have been prematurely finalized", exit 255 or a crash report after the results were written).
    /// </summary>
    public sealed class HeadlessExit : MonoBehaviour
    {
        int _code, _frames;
        static HeadlessExit _pending;

        /// <summary>Quit with <paramref name="code"/> after <paramref name="frames"/> more frames (first request wins).</summary>
        public static void Request(int code, int frames = 3)
        {
            if (_pending != null) return;
            var go = new GameObject("HeadlessExit");
            DontDestroyOnLoad(go);
            _pending = go.AddComponent<HeadlessExit>();
            _pending._code = code;
            _pending._frames = Math.Max(1, frames);
            Debug.Log($"[tensei] exit {code} requested");
        }

        void Update()
        {
            if (--_frames > 0) return;
            enabled = false;
            Debug.Log($"[tensei] exit {_code}");
            Application.Quit(_code);
        }
    }
}
