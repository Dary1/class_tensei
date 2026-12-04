using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;
using Xunit.Abstractions;

namespace Tensei.Core.Tests
{
    /// <summary>
    /// Recorded waves (bundle.json + result.json pairs of semester simulations and server instances) replay to the recorded
    /// final hash, end tick, checkpoints and log/error texts (REQ-0031) with the current core and library. Runs only when TENSEI_REPLAY_DIRS lists
    /// directories (colon-separated) to search — a core/library change proves "no behaviour change for scripts that
    /// worked" with it (REQ-0030).
    /// </summary>
    public class RecordedWaveReplayTests
    {
        private readonly ITestOutputHelper _out;
        public RecordedWaveReplayTests(ITestOutputHelper o) { _out = o; }

        [Fact]
        public void RecordedWavesReplayToTheRecordedHashesWhenRequested()
        {
            var dirs = Environment.GetEnvironmentVariable("TENSEI_REPLAY_DIRS");
            if (string.IsNullOrEmpty(dirs)) return;
            int same = 0, skipped = 0;
            var diffs = new List<string>();
            foreach (var root in dirs.Split(':').Where(Directory.Exists))
                foreach (var bf in Directory.EnumerateFiles(root, "bundle.json", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.Ordinal))
                {
                    var rf = Path.Combine(Path.GetDirectoryName(bf), "result.json");
                    if (!File.Exists(rf)) { skipped++; continue; }
                    var b = BundleJson.Parse(File.ReadAllText(bf));
                    if (b.LibraryHash != Tensei.Library.LibraryInfo.Hash) { skipped++; _out.WriteLine("other library " + b.LibraryHash + ": " + bf); continue; }
                    var rec = WaveResultJson.Parse(File.ReadAllText(rf));
                    var r = Simulation.RunToEnd(b);
                    bool state = r.FinalHash == rec.FinalHash && r.EndTick == rec.EndTick && r.Outcome == rec.Outcome && (rec.Checkpoints.Count == 0 || r.Checkpoints.SequenceEqual(rec.Checkpoints));
                    bool texts = r.TextDigest() == rec.TextDigest();   // REQ-0031: the recorded log / error texts reproduce too
                    if (state && texts) same++;
                    else diffs.Add(bf + ": " + (state ? "" : rec.FinalHash + " → " + r.FinalHash + " ") + (texts ? "" : "texts " + rec.TextDigest() + " → " + r.TextDigest()));
                }
            _out.WriteLine("replayed " + (same + diffs.Count) + ": identical " + same + ", different " + diffs.Count + ", skipped " + skipped);
            File.WriteAllText(Environment.GetEnvironmentVariable("TENSEI_REPLAY_OUT") ?? Path.Combine(Path.GetTempPath(), "tensei-replay.txt"),
                "identical " + same + "\ndifferent " + diffs.Count + "\nskipped " + skipped + "\n" + string.Join("\n", diffs) + "\n");
            Assert.True(same > 0, "no recorded wave found");
            Assert.Empty(diffs);
        }
    }
}
