using System;
using System.Collections.Generic;

namespace Tensei.Core
{
    /// <summary>
    /// The deterministic battle simulation (frozen interface I7, 10-game-rules §18).
    /// One instance = one wave. Integer-only, no RNG, fixed 20 ticks per second.
    /// </summary>
    public sealed class Simulation : IDisposable
    {
        private readonly SimWorld _world;

        /// <summary>Uses the default script host (Tensei.Library when present, <see cref="ScriptHosts"/>).
        /// Throws when the bundle contains Lua but no host is available.</summary>
        public Simulation(SimBundle bundle) : this(bundle, ResolveHost(bundle)) { }

        /// <summary>Additive overload (proposed): explicit script host, e.g. <see cref="NullScriptHost"/>.</summary>
        public Simulation(SimBundle bundle, IScriptHost scriptHost)
        {
            if (bundle == null) throw new ArgumentNullException(nameof(bundle));
            _world = new SimWorld(bundle, scriptHost ?? NullScriptHost.Instance);
        }

        /// <summary>Next tick to run.</summary>
        public int Tick => _world.Tick;

        public SimPhase Phase => _world.Phase;

        /// <summary>Run exactly one tick (no-op once the wave has ended).</summary>
        public void Step() => _world.Step();

        /// <summary>Events since the last drain, in emission order.</summary>
        public IReadOnlyList<SimEvent> DrainEvents() => _world.DrainEvents();

        /// <summary>Read-only snapshot (cached until the next <see cref="Step"/>).</summary>
        public SimView View => _world.BuildView();

        /// <summary>Last checkpoint hash, "%016x" ("0000000000000000" before the first checkpoint).</summary>
        public string CheckpointHash => _world.CheckpointHashHex;

        /// <summary>Non-null once <see cref="Phase"/> != Running.</summary>
        public WaveResult Result => _world.Result;

        /// <summary>Library-facing world (effects, selectors, test API). Not part of the I7 freeze.</summary>
        public SimWorld World => _world;

        /// <summary>Run until the wave ends (headless; server, tools, tests).</summary>
        public static WaveResult RunToEnd(SimBundle b)
        {
            using (var sim = new Simulation(b))
            {
                return sim.RunToEndInstance();
            }
        }

        /// <summary>Run this instance until the wave ends and return the result.</summary>
        public WaveResult RunToEndInstance()
        {
            while (Phase == SimPhase.Running) Step();
            return Result;
        }

        public void Dispose() => _world.Dispose();

        private static IScriptHost ResolveHost(SimBundle bundle)
        {
            if (!BundleHasLua(bundle)) return NullScriptHost.Instance;
            var host = ScriptHosts.CreateDefault();
            if (host != null) return host;
            throw new InvalidOperationException("bundle contains Lua but Tensei.Library (script host) is not loaded");
        }

        public static bool BundleHasLua(SimBundle b)
        {
            foreach (var u in b.Units) if (!string.IsNullOrEmpty(u.Skill?.Lua)) return true;
            foreach (var i in b.Items) if (!string.IsNullOrEmpty(i.Lua)) return true;
            return false;
        }
    }
}
