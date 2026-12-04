using System;
using System.Collections.Generic;

namespace Tensei.Cabinet.App
{
    /// <summary>Command-line options (50-unity-client §1).</summary>
    public sealed class AppArgs
    {
        public string Server;          // --tensei-server ws://127.0.0.1:8920/ws/cabinet
        public string TokenFile;       // --tensei-token-file <path>
        public string Autotest;        // --tensei-autotest <scenario>  (enables autotest_* protocol messages)
        public string Artifacts;       // --tensei-artifacts <dir>     (screenshots, metrics)
        public string HashCheck;       // --tensei-hashcheck <bundle.json>
        public string HashOut;         // --tensei-hash-out <result.json>
        public string FramesOut;       // --tensei-frames-out <dir>  (hashcheck also records fallback frames)
        public string LuaProbe;        // --tensei-luaprobe <dir>  (tests/lua_probe: Lua number/text probe, REQ-0031)
        public string LuaProbeOut;     // --tensei-luaprobe-out <file>  (this runtime's results)
        public string Mock;            // --tensei-mock <dir>  (no server: scripted mock in-process)
        public string Metrics;         // --tensei-metrics <file.csv>
        public string BakeIn, BakeOut; // --tensei-bake-avatars <in> <out>
        public float OutputScale = 1f; // --output-scale 0.5
        public bool ShowStatus;        // --tensei-status (F1 overlay on at start)

        public static AppArgs Parse(IList<string> a)
        {
            var r = new AppArgs();
            for (int i = 0; i < a.Count; i++)
            {
                string Next() => i + 1 < a.Count ? a[++i] : throw new ArgumentException("missing value for " + a[i]);
                switch (a[i])
                {
                    case "--tensei-server": r.Server = Next(); break;
                    case "--tensei-token-file": r.TokenFile = Next(); break;
                    case "--tensei-autotest": r.Autotest = Next(); break;
                    case "--tensei-artifacts": r.Artifacts = Next(); break;
                    case "--tensei-hashcheck": r.HashCheck = Next(); break;
                    case "--tensei-hash-out": r.HashOut = Next(); break;
                    case "--tensei-frames-out": r.FramesOut = Next(); break;
                    case "--tensei-luaprobe": r.LuaProbe = Next(); break;
                    case "--tensei-luaprobe-out": r.LuaProbeOut = Next(); break;
                    case "--tensei-mock": r.Mock = Next(); break;
                    case "--tensei-metrics": r.Metrics = Next(); break;
                    case "--tensei-bake-avatars": r.BakeIn = Next(); r.BakeOut = Next(); break;
                    case "--output-scale": r.OutputScale = float.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
                    case "--tensei-status": r.ShowStatus = true; break;
                }
            }
            return r;
        }

        public static AppArgs FromEnvironment() => Parse(Environment.GetCommandLineArgs());
    }
}
