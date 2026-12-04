using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace Tensei.Cabinet.Sim
{
    /// <summary>Chooses the simulation implementation: the shared core when the <c>jp.class-tensei.core</c> package is
    /// present (define TENSEI_CORE via the asmdef version define), otherwise the stand-in stub.</summary>
    public static class SimFactory
    {
#if TENSEI_CORE
        public const bool UsesCore = true;
#else
        public const bool UsesCore = false;
#endif
        /// <summary>Library hash this client can replay (bundle <c>library_hash</c> must match, else fallback frames).</summary>
        public static string LibraryHash
        {
            get
            {
#if TENSEI_CORE
                return CoreWaveSim.LibraryHash;
#else
                return "stub000000000000";
#endif
            }
        }

        public static string CoreCommit
        {
            get
            {
#if TENSEI_CORE
                return CoreWaveSim.CoreCommit;
#else
                return "stub";
#endif
            }
        }

        /// <summary>REQ-0031: runs the Lua number/text probe of <paramref name="dir"/> (tests/lua_probe) in this runtime's student
        /// sandbox; returns the results and, in <paramref name="diffs"/>, the differences from its expected.tsv (empty =
        /// identical). Null without the core package.</summary>
        public static string LuaProbe(string dir, out List<string> diffs)
        {
#if TENSEI_CORE
            string actual = Tensei.Library.Lua.LuaProbe.Run(System.IO.File.ReadAllText(System.IO.Path.Combine(dir, "probe.lua")),
                System.IO.File.ReadAllText(System.IO.Path.Combine(dir, "cases.tsv")));
            string exp = System.IO.Path.Combine(dir, "expected.tsv");
            diffs = System.IO.File.Exists(exp) ? Tensei.Library.Lua.LuaProbe.Compare(actual, System.IO.File.ReadAllText(exp)) : new List<string>();
            return actual;
#else
            diffs = new List<string>();
            return null;
#endif
        }

        public static IWaveSim Create(string bundleJson, JObject bundle)
        {
#if TENSEI_CORE
            return new CoreWaveSim(bundleJson);
#else
            return new StubWaveSim(bundle);
#endif
        }

        public sealed class Verdict
        {
            public string FinalHash, Outcome; public int EndTick; public List<string> Checkpoints = new List<string>();
            /// <summary>Digest of the wave's log and error texts (WaveResult.TextDigest), "" without the core (REQ-0031).</summary>
            public string TextDigest = "";
        }

        /// <summary>Digest of the wave's log and error texts (WaveResult.TextDigest, REQ-0030): the golden check compares it
        /// with the CoreCLR value, so the cabinet is proven to show the same texts. Empty without the core package.</summary>
        public static string TextDigest(string bundleJson)
        {
#if TENSEI_CORE
            return Tensei.Core.Simulation.RunToEnd(Tensei.Core.BundleJson.Parse(bundleJson)).TextDigest();
#else
            return "";
#endif
        }

        /// <summary>Headless run to the end with checkpoint collection (verification step, --tensei-hashcheck).</summary>
        public static Verdict RunToEnd(string bundleJson, JObject bundle)
        {
            var v = new Verdict();
            using (var sim = Create(bundleJson, bundle))
            {
                var sink = new List<CabinetEvent>();
                string last = null;
                while (sim.Outcome == SimOutcome.Running && sim.Tick < 13000)
                {
                    int t = sim.Tick;
                    sim.Step();
                    sink.Clear(); sim.DrainEvents(sink);
                    if (t % 20 == 19 || sim.Outcome != SimOutcome.Running)
                        if (sim.CheckpointHash != last) { v.Checkpoints.Add(sim.CheckpointHash); last = sim.CheckpointHash; }
                }
                v.FinalHash = sim.CheckpointHash;
#if TENSEI_CORE
                if (sim is CoreWaveSim core) v.TextDigest = core.TextDigest;
#endif
                v.Outcome = sim.Outcome == SimOutcome.Won ? "win" : "loss";
                v.EndTick = sim.Tick - 1;
            }
            return v;
        }
    }
}
