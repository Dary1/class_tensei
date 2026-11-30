using System;
using System.Collections.Generic;
using Tensei.Cabinet.Sim;

namespace Tensei.Cabinet.App
{
    /// <summary>
    /// Realtime playback of one wave (50-unity-client §5.3): a fixed accumulator on unscaled time steps the sim at
    /// exactly 20 ticks/s × speed; the renderer interpolates between the previous and the current frame.
    /// Plain C# so the soak and edit-mode tests can drive it without a scene.
    /// </summary>
    public sealed class WavePlayer : IDisposable
    {
        public IWaveSim Sim { get; private set; }
        public readonly BoardFrame Prev = new BoardFrame(), Cur = new BoardFrame();
        public readonly List<CabinetEvent> Events = new List<CabinetEvent>(256);
        public float Speed = 1f;
        public int MaxStepsPerFrame = 400;
        double _acc;
        public float Alpha => (float)Math.Max(0.0, Math.Min(1.0, _acc));
        public bool Finished => Sim == null || Sim.Outcome != SimOutcome.Running;
        public int CheckpointIndex { get; private set; }
        public string LastCheckpoint { get; private set; }
        public event Action<int, string> Checkpoint;          // (index, hash)
        public event Action<CabinetEvent> Event;

        public void Start(IWaveSim sim, float speed)
        {
            Sim?.Dispose();
            Sim = sim;
            Speed = speed;
            _acc = 0;
            CheckpointIndex = 0;
            LastCheckpoint = null;
            Sim.Fill(Cur);
            Prev.CopyFrom(Cur);
        }

        /// <summary>Headless fast-forward to <paramref name="tick"/> (resume after a reconnect, replay from a tick).</summary>
        public void FastForward(int tick)
        {
            while (!Finished && Sim.Tick < tick) StepOnce(false);
            Sim.Fill(Cur);
            Prev.CopyFrom(Cur);
        }

        void StepOnce(bool emit)
        {
            int t = Sim.Tick;
            Sim.Step();
            Events.Clear();
            Sim.DrainEvents(Events);
            if (emit && Event != null) foreach (var e in Events) Event(e);
            if (Sim.HasHashes && (t % 20 == 19 || Sim.Outcome != SimOutcome.Running) && Sim.CheckpointHash != LastCheckpoint)
            {
                LastCheckpoint = Sim.CheckpointHash;
                CheckpointIndex++;
                if (emit) Checkpoint?.Invoke(CheckpointIndex, LastCheckpoint);
            }
        }

        /// <summary>Advances by real time <paramref name="dt"/>; returns the number of ticks executed.</summary>
        public int Advance(double dt)
        {
            if (Sim == null) return 0;
            if (Finished) { _acc = 1; return 0; }
            _acc += dt * Speed * Geo.TicksPerSecond;
            int n = 0;
            while (_acc >= 1.0 - 1e-6 && !Finished && n < MaxStepsPerFrame)
            {
                Prev.CopyFrom(Cur);
                StepOnce(true);
                Sim.Fill(Cur);
                _acc -= 1.0;
                n++;
            }
            if (n == MaxStepsPerFrame) _acc = Math.Min(_acc, 1.0); // never spiral
            if (Finished) _acc = 1;
            return n;
        }

        public void Dispose() { Sim?.Dispose(); Sim = null; }
    }
}
