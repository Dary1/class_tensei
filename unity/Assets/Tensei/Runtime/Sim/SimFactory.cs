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
                v.Outcome = sim.Outcome == SimOutcome.Won ? "win" : "loss";
                v.EndTick = sim.Tick - 1;
            }
            return v;
        }
    }
}
