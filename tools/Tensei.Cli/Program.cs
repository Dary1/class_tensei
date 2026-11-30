using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Tensei.Content;
using Tensei.Core;
using Tensei.Library;

namespace Tensei.Cli
{
    /// <summary>
    /// tensei-cli (REQ-0004/0005). Commands:
    ///   run &lt;bundle.json&gt; [--events] [--json] [--out result.json] [--events-out events.jsonl]
    ///       run a wave; print the result summary, final hash and (with --events) the event log
    ///   replay &lt;bundle.json&gt; --expect &lt;hash&gt;   run and compare the final hash (exit 1 on mismatch)
    ///   validate-stage &lt;stage.yaml&gt; [--test] [--rules rules.yaml]   stage validation (30-content-format §4)
    ///   validate-student &lt;dir&gt; [--rules rules.yaml]   student folder validation (30-content-format §2)
    ///   test &lt;student dir&gt; [--content content] [--json]   student tests (20-lua-api §8), Japanese output
    ///   catalogue [--lang ja] [--out file]   「効果の一覧」 (20-lua-api §11)
    ///   library-hash   print the library hash for bundles
    /// Exit codes: 0 ok, 1 failure / mismatch / invalid, 2 usage or input error.
    /// </summary>
    public static class Program
    {
        public static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            if (args.Length == 0) return Usage();
            var opts = new Args(args.Skip(1).ToArray());
            try
            {
                switch (args[0])
                {
                    case "run": return Run(opts, null);
                    case "replay": return Run(opts, opts.Get("--expect") ?? throw new UsageException("replay needs --expect <hash>"));
                    case "validate-stage": return ValidateStage(opts);
                    case "validate-student": return ValidateStudent(opts);
                    case "test": return Test(opts);
                    case "catalogue": return CatalogueCmd(opts);
                    case "library-hash": Console.WriteLine(LibraryInfo.Hash); return 0;
                    case "-h": case "--help": case "help": Usage(); return 0;
                    default: return Usage();
                }
            }
            catch (UsageException ex) { Console.Error.WriteLine("usage: " + ex.Message); return 2; }
            catch (FileNotFoundException ex) { Console.Error.WriteLine("ファイルがありません: " + ex.FileName); return 2; }
            catch (DirectoryNotFoundException ex) { Console.Error.WriteLine("フォルダがありません: " + ex.Message); return 2; }
            catch (Newtonsoft.Json.JsonException ex) { Console.Error.WriteLine("JSONを読めません: " + ex.Message); return 2; }
        }

        private static int Usage()
        {
            Console.Error.WriteLine("usage: tensei-cli <run|replay|validate-stage|validate-student|test|catalogue|library-hash> ...");
            Console.Error.WriteLine("  run <bundle.json> [--events] [--json] [--out result.json] [--events-out events.jsonl]");
            Console.Error.WriteLine("  replay <bundle.json> --expect <hash>");
            Console.Error.WriteLine("  validate-stage <stage.yaml> [--test] [--rules rules.yaml]");
            Console.Error.WriteLine("  validate-student <dir> [--rules rules.yaml]");
            Console.Error.WriteLine("  test <student dir> [--content content] [--json]");
            Console.Error.WriteLine("  catalogue [--lang ja] [--out file]");
            return 2;
        }

        private sealed class UsageException : Exception { public UsageException(string m) : base(m) { } }

        private sealed class Args
        {
            public readonly List<string> Positional = new List<string>();
            private readonly Dictionary<string, string> _named = new Dictionary<string, string>(StringComparer.Ordinal);
            private readonly HashSet<string> _flags = new HashSet<string>(StringComparer.Ordinal);
            private static readonly HashSet<string> WithValue = new HashSet<string> { "--expect", "--out", "--events-out", "--rules", "--content", "--lang", "--filter" };

            public Args(string[] a)
            {
                for (int i = 0; i < a.Length; i++)
                {
                    if (WithValue.Contains(a[i])) { if (i + 1 >= a.Length) throw new UsageException(a[i] + " needs a value"); _named[a[i]] = a[++i]; }
                    else if (a[i].StartsWith("--", StringComparison.Ordinal)) _flags.Add(a[i]);
                    else Positional.Add(a[i]);
                }
            }

            public string Get(string k) => _named.TryGetValue(k, out var v) ? v : null;
            public bool Flag(string k) => _flags.Contains(k);
            public string Pos(int i, string what) => i < Positional.Count ? Positional[i] : throw new UsageException("missing " + what);
        }

        private static void WriteAtomic(string path, string text)
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, text, new UTF8Encoding(false));
            File.Move(tmp, path, true);
        }

        // ------------------------------------------------------------ run / replay

        private static int Run(Args a, string expect)
        {
            var path = a.Pos(0, "<bundle.json>");
            var bundle = BundleJson.Parse(File.ReadAllText(path, Encoding.UTF8));
            var events = new List<SimEvent>();
            var sw = Stopwatch.StartNew();
            WaveResult r;
            using (var sim = new Simulation(bundle))
            {
                while (sim.Phase == SimPhase.Running)
                {
                    sim.Step();
                    events.AddRange(sim.DrainEvents());
                }
                r = sim.Result;
            }
            sw.Stop();
            var resultJson = WaveResultJson.Write(r);
            if (a.Get("--out") != null) WriteAtomic(a.Get("--out"), resultJson + "\n");
            if (a.Get("--events-out") != null)
            {
                var sb = new StringBuilder();
                foreach (var e in events) sb.Append(CanonicalJson.Serialize(e, false)).Append('\n');
                WriteAtomic(a.Get("--events-out"), sb.ToString());
            }
            if (a.Flag("--json"))
            {
                Console.WriteLine(resultJson);
            }
            else
            {
                Console.WriteLine("outcome     " + r.Outcome);
                Console.WriteLine("temple_hp   " + r.TempleHp.ToString(CultureInfo.InvariantCulture));
                Console.WriteLine("end_tick    " + r.EndTick.ToString(CultureInfo.InvariantCulture) + " (" + Units.TicksToSeconds(r.EndTick + 1).ToString("0.00", CultureInfo.InvariantCulture) + " s)");
                Console.WriteLine("spawned     " + r.Spawned + "  killed " + r.Killed + "  leaked " + r.Leaked);
                Console.WriteLine("mvp         " + r.Mvp);
                Console.WriteLine("lua_errors  " + r.Errors.Count);
                Console.WriteLine("final_hash  " + r.FinalHash);
                Console.WriteLine("bundle_sha  " + r.BundleSha256);
                Console.WriteLine("elapsed_ms  " + sw.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture));
            }
            if (a.Flag("--events"))
                foreach (var e in events) Console.WriteLine(CanonicalJson.Serialize(e, false));
            if (expect != null)
            {
                bool ok = string.Equals(expect, r.FinalHash, StringComparison.Ordinal);
                Console.WriteLine(ok ? "replay      OK" : "replay      MISMATCH expected " + expect + " got " + r.FinalHash);
                return ok ? 0 : 1;
            }
            return 0;
        }

        // ------------------------------------------------------------ validation

        private static RulesConfig LoadRules(Args a, out int rc)
        {
            rc = 0;
            var rp = a.Get("--rules");
            if (rp == null) return RulesConfig.CreateDefault();
            var r = RulesYaml.Load(rp);
            foreach (var e in r.Errors) { Console.WriteLine(e.ToString()); rc = 1; }
            return r.Value.Sim;
        }

        private static int ValidateStage(Args a)
        {
            var path = a.Pos(0, "<stage.yaml>");
            var rules = LoadRules(a, out int rc);
            var s = StageYaml.Load(path);
            var errors = new List<ContentError>(s.Errors);
            if (s.Value != null) errors.AddRange(StageYaml.Validate(s.Value, rules, a.Flag("--test") ? StageKind.Test : StageKind.Production, path));
            foreach (var e in errors) Console.WriteLine(e.ToString());
            Console.WriteLine(errors.Count == 0 && rc == 0 ? "OK: " + path : "NG: " + errors.Count + " 件の問題");
            return errors.Count == 0 && rc == 0 ? 0 : 1;
        }

        private static int ValidateStudent(Args a)
        {
            var dir = a.Pos(0, "<student dir>");
            if (!Directory.Exists(dir)) throw new DirectoryNotFoundException(dir);
            var rules = LoadRules(a, out int rc);
            var s = StudentFolder.Load(dir);
            var errors = new List<ContentError>(s.Errors);
            errors.AddRange(StudentFolder.Validate(s.Value, rules));
            foreach (var e in errors) Console.WriteLine(e.ToString());
            Console.WriteLine(errors.Count == 0 && rc == 0 ? "OK: " + s.Value.Id : "NG: " + errors.Count + " 件の問題");
            return errors.Count == 0 && rc == 0 ? 0 : 1;
        }

        // ------------------------------------------------------------ student tests, catalogue

        private static int Test(Args a)
        {
            var dir = a.Pos(0, "<student dir>");
            if (!Directory.Exists(dir)) throw new DirectoryNotFoundException(dir);
            var content = a.Get("--content") ?? FindContentRoot(dir);
            var report = StudentTests.Run(dir, content, new TestRunOptions { Filter = a.Get("--filter") });
            Console.WriteLine(a.Flag("--json") ? report.ToJson() : report.ToJapaneseText());
            return report.GateOk ? 0 : 1;
        }

        /// <summary>content/students/&lt;id&gt; → content.</summary>
        private static string FindContentRoot(string studentDir)
        {
            var d = new DirectoryInfo(Path.GetFullPath(studentDir));
            if (d.Parent != null && d.Parent.Name == "students" && d.Parent.Parent != null) return d.Parent.Parent.FullName;
            return "content";
        }

        private static int CatalogueCmd(Args a)
        {
            var md = Catalogue.Markdown(a.Get("--lang") ?? "ja");
            var outPath = a.Get("--out");
            if (outPath != null) WriteAtomic(outPath, md);
            else Console.Write(md);
            return 0;
        }
    }
}
