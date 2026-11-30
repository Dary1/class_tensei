using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Xunit;

namespace Tensei.Core.Tests
{
    /// <summary>10-game-rules §17: determinism, hashing, and the ban on floats / RNG / clocks in the sim.</summary>
    public class DeterminismTests
    {
        [Fact]
        public void SameBundleSameCheckpointsTwice()
        {
            var b = Scenarios.Fixture25(Kit.Snake(), 3);
            var r1 = Simulation.RunToEnd(BundleJson.Clone(b));
            var r2 = Simulation.RunToEnd(BundleJson.Clone(b));
            Assert.Equal(r1.Checkpoints, r2.Checkpoints);
            Assert.Equal(r1.FinalHash, r2.FinalHash);
            Assert.Equal(WaveResultJson.Write(r1), WaveResultJson.Write(r2));
            Assert.True(r1.Checkpoints.Count > 10);
        }

        [Fact]
        public void SerialisedBundleGivesSameHash()
        {
            var b = Scenarios.Fixture25(Kit.Fork(), 2);
            var text = BundleJson.Write(b);
            var r1 = Simulation.RunToEnd(b);
            var r2 = Simulation.RunToEnd(BundleJson.Parse(text));
            Assert.Equal(r1.FinalHash, r2.FinalHash);
            Assert.Equal(r1.BundleSha256, r2.BundleSha256);
        }

        [Fact]
        public void AnyPlacementChangeChangesTheHash()
        {
            var b = Scenarios.Fixture25(Kit.Snake(), 3);
            var h0 = Simulation.RunToEnd(BundleJson.Clone(b)).FinalHash;
            var b2 = BundleJson.Clone(b);
            b2.Placements[7].X += 1;
            Assert.NotEqual(h0, Simulation.RunToEnd(b2).FinalHash);
        }

        [Fact]
        public void HashIsChainedFnv1a64()
        {
            var h = Fnv1a64.Start();
            Assert.Equal(14695981039346656037UL, h.Value);
            h.Byte((byte)'a');
            Assert.Equal(0xaf63dc4c8601ec8cUL, h.Value); // FNV-1a 64 test vector for "a"
            Assert.Equal("af63dc4c8601ec8c", Fnv1a64.Hex(h.Value));
        }

        [Fact]
        public void CheckpointEveryTwentyTicksPlusEndTick()
        {
            var st = Kit.Straight();
            var r = Simulation.RunToEnd(Kit.Bundle(st, new (UnitSpec, Placement)[0], Kit.Group("grunt", 1)));
            Assert.Equal(466, r.EndTick);
            Assert.Equal(467 / 20 + 1, r.Checkpoints.Count); // ticks 19, 39, …, 459 and the end tick 466
            Assert.Equal(r.Checkpoints[r.Checkpoints.Count - 1], r.FinalHash);
        }

        // ------------------------------------------------------------ static enforcement over the Tensei.Core assembly

        private static readonly Assembly Core = typeof(Simulation).Assembly;

        [Fact]
        public void NoFloatOrDoubleFieldsAnywhereInCore()
        {
            var bad = new List<string>();
            foreach (var t in Core.GetTypes())
                foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if (f.FieldType == typeof(float) || f.FieldType == typeof(double) || f.FieldType == typeof(float?) || f.FieldType == typeof(double?))
                        bad.Add(t.FullName + "." + f.Name);
            Assert.Empty(bad);
        }

        [Fact]
        public void NoDecimalInSimState()
        {
            foreach (var t in new[] { typeof(SimWorld), typeof(UnitState), typeof(EnemyState), typeof(StatusInstance), typeof(StageGeometry), typeof(LaneGeometry) })
                foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                    Assert.False(f.FieldType == typeof(decimal) || f.FieldType == typeof(decimal?), t.Name + "." + f.Name);
        }

        /// <summary>Methods allowed to touch floating point (boundary conversions, documented in 10-game-rules §1).</summary>
        private static readonly HashSet<string> FloatAllowed = new HashSet<string> { "Tensei.Core.Units::PxToLu" };

        private static readonly string[] BannedTypes =
        {
            "System.Random", "System.DateTime", "System.DateTimeOffset", "System.Guid", "System.Diagnostics.Stopwatch",
            "System.Threading.Tasks.Parallel", "System.Threading.Tasks.Task", "System.Threading.Thread", "System.Environment",
            "System.Security.Cryptography.RandomNumberGenerator",
        };

        [Fact]
        public void NoFloatingPointOpcodesOrBannedApisInCoreIL()
        {
            var problems = new List<string>();
            foreach (var t in Core.GetTypes())
            {
                foreach (var m in t.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Cast<MethodBase>()
                             .Concat(t.GetConstructors(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)))
                {
                    var body = m.GetMethodBody();
                    if (body == null) continue;
                    string name = (t.FullName ?? t.Name) + "::" + m.Name;
                    foreach (var (op, operand) in IlReader.Read(body.GetILAsByteArray()))
                    {
                        if (op == OpCodes.Ldc_R4 || op == OpCodes.Ldc_R8 || op == OpCodes.Conv_R4 || op == OpCodes.Conv_R8 || op == OpCodes.Conv_R_Un)
                        {
                            if (!FloatAllowed.Contains(name)) problems.Add(name + ": " + op.Name);
                        }
                        if (op.OperandType == OperandType.InlineMethod)
                        {
                            MethodBase callee;
                            try { callee = m.Module.ResolveMethod(operand, t.IsGenericType ? t.GetGenericArguments() : null, m.IsGenericMethod ? m.GetGenericArguments() : null); }
                            catch (ArgumentException) { continue; }
                            var dt = callee.DeclaringType?.FullName ?? "";
                            foreach (var bt in BannedTypes)
                                if (dt == bt) problems.Add(name + " calls " + dt + "." + callee.Name);
                            if (callee.Name == "GetHashCode" && callee.DeclaringType == typeof(string)) problems.Add(name + " uses string.GetHashCode");
                        }
                    }
                }
            }
            Assert.Empty(problems);
        }

        [Fact]
        public void NoStaticMutableStateInSim()
        {
            var bad = new List<string>();
            foreach (var t in Core.GetTypes())
                foreach (var f in t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (f.IsLiteral || f.IsInitOnly) continue;
                    if (f.Name.Contains("<")) continue; // compiler-generated caches (lambdas)
                    bad.Add(t.FullName + "." + f.Name);
                }
            Assert.Empty(bad);
        }
    }

    /// <summary>Minimal IL walker (opcode + 4-byte token operand for inline method calls).</summary>
    internal static class IlReader
    {
        private static readonly OpCode[] One = new OpCode[0x100];
        private static readonly OpCode[] Two = new OpCode[0x100];

        static IlReader()
        {
            foreach (var f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                var op = (OpCode)f.GetValue(null);
                ushort v = (ushort)op.Value;
                if (op.Size == 1) One[v] = op; else Two[v & 0xff] = op;
            }
        }

        public static IEnumerable<(OpCode op, int operand)> Read(byte[] il)
        {
            int i = 0;
            while (i < il.Length)
            {
                OpCode op;
                if (il[i] == 0xFE) { op = Two[il[i + 1]]; i += 2; } else { op = One[il[i]]; i += 1; }
                int operand = 0;
                switch (op.OperandType)
                {
                    case OperandType.InlineNone: break;
                    case OperandType.ShortInlineBrTarget: case OperandType.ShortInlineI: case OperandType.ShortInlineVar: i += 1; break;
                    case OperandType.InlineVar: i += 2; break;
                    case OperandType.InlineI8: case OperandType.InlineR: i += 8; break;
                    case OperandType.ShortInlineR: i += 4; break;
                    case OperandType.InlineSwitch:
                        int n = BitConverter.ToInt32(il, i);
                        i += 4 + 4 * n;
                        break;
                    default:
                        operand = BitConverter.ToInt32(il, i);
                        i += 4;
                        break;
                }
                yield return (op, operand);
            }
        }
    }
}
