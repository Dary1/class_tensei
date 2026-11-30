using System;

namespace Tensei.Core
{
    /// <summary>
    /// Script execution seam between the core and the library (REQ-0004 decision). The core decides WHEN a skill or
    /// item hook runs (tick order, 10-game-rules §16); the host decides HOW (Lua sandbox, 20-lua-api).
    /// <see cref="NullScriptHost"/> runs nothing (skills do nothing) and is used by core-only tests.
    /// </summary>
    public interface IScriptHost : IDisposable
    {
        /// <summary>Called once at wave start, before tick 0: compile every skill / item script for its holder.
        /// Load errors are reported through <see cref="SimWorld.ReportScriptError"/>.</summary>
        void Attach(SimWorld world);

        /// <summary>True when the unit in <paramref name="slot"/> has a loaded, not disabled skill script.</summary>
        bool HasSkill(int slot);

        /// <summary>Run <c>cast(me)</c> of the unit in <paramref name="slot"/>.</summary>
        void CastSkill(int slot);

        /// <summary>True when the item at <paramref name="equipIndex"/> of the holder has a loaded, enabled
        /// script that defines <paramref name="hook"/>.</summary>
        bool HasItemHook(int slot, int equipIndex, string hook);

        /// <summary>Run one item hook as the holder. <paramref name="arg"/> = target/attacker/enemy (or None),
        /// <paramref name="amount"/> = HP lost for on_hurt.</summary>
        void RunItemHook(int slot, int equipIndex, string hook, EntityRef arg, int amount);

        /// <summary>Step 3 of the tick: run deferred callbacks (me:after) due at <paramref name="tick"/>, in
        /// scheduling order.</summary>
        void RunDeferred(int tick);

        /// <summary>Evaluate a trigger kind the core does not know (library extension triggers).
        /// Returns false when the kind is unknown to the host too.</summary>
        bool TryEvaluateTrigger(int slot, TriggerSpec trigger, out bool satisfied);
    }

    /// <summary>Host that runs no scripts.</summary>
    public sealed class NullScriptHost : IScriptHost
    {
        public static readonly NullScriptHost Instance = new NullScriptHost();
        public void Attach(SimWorld world) { }
        public bool HasSkill(int slot) => false;
        public void CastSkill(int slot) { }
        public bool HasItemHook(int slot, int equipIndex, string hook) => false;
        public void RunItemHook(int slot, int equipIndex, string hook, EntityRef arg, int amount) { }
        public void RunDeferred(int tick) { }
        public bool TryEvaluateTrigger(int slot, TriggerSpec trigger, out bool satisfied) { satisfied = false; return false; }
        public void Dispose() { }
    }

    /// <summary>
    /// Finds the default script host: the type <c>Tensei.Library.LuaScriptHost</c> in assembly
    /// <c>Tensei.Library</c> (parameterless constructor). Returns null when the library is not present.
    /// </summary>
    public static class ScriptHosts
    {
        public const string LibraryAssembly = "Tensei.Library";
        public const string LibraryHostType = "Tensei.Library.LuaScriptHost";

        public static IScriptHost CreateDefault()
        {
            Type t = null;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.GetName().Name == LibraryAssembly) { t = asm.GetType(LibraryHostType, false); break; }
            }
            if (t == null)
            {
                try { t = Type.GetType(LibraryHostType + ", " + LibraryAssembly, false); }
                catch (Exception) { t = null; }
            }
            if (t == null) return null;
            return (IScriptHost)Activator.CreateInstance(t);
        }
    }
}
