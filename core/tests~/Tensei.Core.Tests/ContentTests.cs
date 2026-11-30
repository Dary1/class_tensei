using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Tensei.Content;
using Xunit;

namespace Tensei.Core.Tests
{
    /// <summary>Tensei.Content: rules.yaml, stage files (30 §4), student folders (30 §2), card templates (20 §10).</summary>
    public class ContentTests
    {
        private static string StageYamlText(StageSpec s) => StageYaml.Write(s);

        [Fact]
        public void AvatarPoseParsesCanonicallyAndRejectsBadValues()  // REQ-0018
        {
            const string head = "schema: 1\nid: x\navatar:\n  source: none\n";
            var errs = AvatarPose.FromStudentYaml(head + "  pose:\n    preset: point\n    bones:\n      rightUpperArm: [0, -80, -10.04]\n", out var p);
            Assert.Empty(errs);
            Assert.Equal("point", p.Preset);
            Assert.Equal("neutral", p.Expression);
            Assert.Equal("{\"preset\":\"point\",\"expression\":\"neutral\",\"bones\":{\"rightUpperArm\":[0.0,-80.0,-10.0]}}",
                p.ToJson().ToString(Newtonsoft.Json.Formatting.None));
            Assert.Empty(AvatarPose.FromStudentYaml(head, out var d));
            Assert.Equal("stand", d.Preset);
            Assert.NotEmpty(AvatarPose.FromStudentYaml(head + "  pose:\n    preset: fly\n", out var bad));
            Assert.Null(bad);
            Assert.NotEmpty(AvatarPose.FromStudentYaml(head + "  pose:\n    bones:\n      hips: [0, 0, 0]\n", out _));
        }

        [Fact]
        public void EveryFixtureStudentHasAValidPose()  // REQ-0018: every fixture unit gets a pose
        {
            var dir = Path.Combine(Golden.RepoRoot(), "content", "students");
            foreach (var d in Directory.GetDirectories(dir))
            {
                var r = StudentFolder.Load(d);
                Assert.DoesNotContain(r.Errors, e => e.Code == "pose");
                Assert.NotNull(r.Value.Student?.Pose);
                Assert.Contains("pose:", File.ReadAllText(Path.Combine(d, "student.yaml")));
            }
        }

        [Fact]
        public void StageYamlRoundTripsAndValidates()
        {
            var st = Kit.Snake("1-1");
            st.Act = 1; st.Index = 1; st.Theme = "forest"; st.Name = "はじまりの草原";
            st.Groups.Add(Kit.Group("grunt", 8, 2, 1.5m));
            st.Groups.Add(Kit.Group("archer", 2, 20, 2, "alternate"));
            var yaml = StageYamlText(st);
            var parsed = StageYaml.Parse(yaml, "1-1.yaml");
            Assert.Empty(parsed.Errors);
            Assert.Equal(BundleJson.Write(new SimBundle { Stage = st }), BundleJson.Write(new SimBundle { Stage = parsed.Value }));
            Assert.Empty(StageYaml.Validate(parsed.Value, RulesConfig.CreateDefault(), StageKind.Production, "1-1.yaml"));
        }

        private static List<string> Codes(StageSpec s, StageKind k = StageKind.Test) =>
            StageYaml.Validate(s, RulesConfig.CreateDefault(), k).Select(e => e.Code).ToList();

        [Fact]
        public void StageValidationCatchesEachRule()
        {
            var good = Kit.Straight("t");
            good.Groups.Add(Kit.Group("grunt", 1));
            Assert.Empty(Codes(good));

            var s = Kit.Straight("t"); s.Map.Rows[3] = s.Map.Rows[3].Substring(0, 17); Assert.Contains("grid_size", Codes(s));
            s = Kit.Straight("t"); s.Map.Rows[0] = "~~~~E~~~~~~~~~~~~~"; Assert.Contains("entrance_count", Codes(s));
            s = Kit.Straight("t"); s.Map.Rows[5] = s.Map.Rows[5].Substring(0, 5) + "X" + s.Map.Rows[5].Substring(6); Assert.Contains("bad_code", Codes(s));
            s = Kit.Straight("t"); s.Map.Rows[0] = "~~~.~~~~~~~~~~~~~~"; Assert.Contains("keep_out", Codes(s));
            s = Kit.Straight("t"); s.Map.Rows[4] = s.Map.Rows[4].Substring(0, 6) + "=" + s.Map.Rows[4].Substring(7); Assert.Contains("orphan_path", Codes(s));
            s = Kit.Straight("t"); s.Map.Lanes[0].Cells.RemoveAt(5); Assert.Contains("lane_not_connected", Codes(s));
            s = Kit.Straight("t"); s.Map.Lanes[0].Cells.RemoveAt(s.Map.Lanes[0].Cells.Count - 1); Assert.Contains("lane_end", Codes(s));
            s = Kit.Straight("t"); s.Map.Lanes[0].Cells.Insert(3, new[] { 2, 8 }); Assert.Contains("lane_revisit", Codes(s));
            s = Kit.Straight("t"); s.Groups.Add(Kit.Group("dragon_king", 1)); Assert.Contains("enemy_unknown", Codes(s));
            s = Kit.Straight("t"); s.Groups.Add(Kit.Group("grunt", 61)); Assert.Contains("count", Codes(s));
            s = Kit.Straight("t"); s.Groups.Add(Kit.Group("grunt", 1, 500)); Assert.Contains("at_s", Codes(s));
            s = Kit.Straight("t"); s.Groups.Add(Kit.Group("grunt", 1, 0, 1, "C")); Assert.Contains("lane_unknown", Codes(s));
            s = Kit.Straight("t"); s.Groups.Add(Kit.Group("grunt", 1, 0, 1, "A", 21)); Assert.Contains("level", Codes(s));
        }

        [Fact]
        public void ProductionRules()
        {
            var s = Kit.Fork("1-2"); s.Act = 1; s.Index = 2; s.Groups.Add(Kit.Group("grunt", 1));
            Assert.Contains("act_lanes", Codes(s, StageKind.Production));
            s = Kit.Straight("1-5"); s.Act = 1; s.Index = 5; s.Wall = true; s.Groups.Add(Kit.Group("grunt", 1));
            Assert.Contains("wall_boss", Codes(s, StageKind.Production));
            s = Kit.Straight("1-3"); s.Act = 1; s.Index = 3; s.Groups.Add(Kit.Group("flyer", 1));
            Assert.Contains("flyers_act", Codes(s, StageKind.Production));
            s = Kit.Straight("x-1"); s.Groups.Add(Kit.Group("grunt", 1));
            Assert.Contains("prod_id", Codes(s, StageKind.Production));
            s = Kit.Straight("1-1"); s.Act = 1; s.Index = 1; s.Wall = true; s.Groups.Add(Kit.Group("grunt", 1));
            Assert.Contains("wall", Codes(s, StageKind.Production));
        }

        [Fact]
        public void YamlSyntaxErrorIsReportedWithLine()
        {
            var r = StageYaml.Parse("schema: 1\nmap:\n  rows: [\n", "bad.yaml");
            Assert.Contains(r.Errors, e => e.Code == "yaml_syntax" && e.Line.HasValue);
        }

        [Fact]
        public void RulesYamlOverridesAndKeepsDefaults()
        {
            var y = "schema: 1\nsim:\n  revive_s: 10\n  temple_hp: 25\neconomy:\n  start_gold: 150\n";
            var r = RulesYaml.Parse(y, "rules.yaml");
            Assert.Empty(r.Errors);
            Assert.Equal(10m, r.Value.Sim.ReviveS);
            Assert.Equal(25, r.Value.Sim.TempleHp);
            Assert.Equal(10, r.Value.Sim.Enemies.Count);
            Assert.Equal(150, r.Value.Economy.StartGold);
            Assert.Equal(100, r.Value.Economy.WinReward(1));
            Assert.Equal(380, r.Value.Economy.WinReward(EconomyConfig.StageNumber("3-5")));
            Assert.Equal(30, r.Value.Economy.LossReward(1));
            Assert.Equal(110, r.Value.Economy.LossReward(15));
            Assert.Contains(RulesYaml.Parse("schema: 1\nbogus: 1\n", "r.yaml").Errors, e => e.Code == "unknown_key");
        }

        // ------------------------------------------------------------------ student folder

        private static string NewStudent(string id, Action<string> tweak = null)
        {
            var root = Path.Combine(Path.GetTempPath(), "tensei-content-" + Guid.NewGuid().ToString("N"), id);
            Directory.CreateDirectory(Path.Combine(root, "unit"));
            Directory.CreateDirectory(Path.Combine(root, "item"));
            Directory.CreateDirectory(Path.Combine(root, "tests"));
            File.WriteAllText(Path.Combine(root, "student.yaml"), "schema: 1\nid: " + id + "\navatar:\n  source: none\n");
            File.WriteAllText(Path.Combine(root, "unit", "unit.yaml"),
                "schema: 1\nname: 氷の魔導士ミナ\nstats: { hp: 4, atk: 7, range: 5, speed: 4 }\nskill:\n  name: 氷の輪\n" +
                "  trigger: { kind: enemies_at_least, count: 3, range: 2 }\n  params:\n    radius:   { type: cells,   value: 2 }\n" +
                "    power:    { type: power,   value: 120 }\n    slow_pct: { type: percent, value: 40 }\n    slow_sec: { type: seconds, value: 3 }\n" +
                "  preview: { shape: self_circle, radius: 2 }\n");
            File.WriteAllText(Path.Combine(root, "unit", "skill.lua"), "function cast(me)\nend\n");
            File.WriteAllText(Path.Combine(root, "unit", "card.md"), "# {{unit.name}}\n");
            File.WriteAllText(Path.Combine(root, "item", "item.yaml"), "schema: 1\nname: 疾風の靴\nstats: { speed: 2, hp: -1 }\nhooks: [on_attack]\nparams:\n  power: { type: power, value: 30 }\n");
            File.WriteAllText(Path.Combine(root, "item", "item.lua"), "function on_attack(me, t)\nend\n");
            File.WriteAllText(Path.Combine(root, "item", "card.md"), "作：{{author}} {{price}}\n");
            File.WriteAllText(Path.Combine(root, "tests", "test_ice.lua"), "function test_x()\nend\n");
            tweak?.Invoke(root);
            return root;
        }

        private static List<string> StudentCodes(string dir)
        {
            var s = StudentFolder.Load(dir);
            var all = new List<ContentError>(s.Errors);
            all.AddRange(StudentFolder.Validate(s.Value, RulesConfig.CreateDefault()));
            return all.Select(e => e.Code).ToList();
        }

        [Fact]
        public void ValidStudentFolderLoadsIntoSpecs()
        {
            var dir = NewStudent("mina");
            Assert.Empty(StudentCodes(dir));
            var c = StudentFolder.Load(dir).Value;
            var u = SpecFactory.ToUnitSpec(c, "ミナ", "abc:def", 180, new[] { "ken", "mina" });
            Assert.Equal("mina", u.Id);
            Assert.Equal(180, u.Skill.CooldownTicks);
            Assert.Equal(new[] { "radius", "power", "slow_pct", "slow_sec" }, u.Skill.Params.Keys.ToArray());
            Assert.Equal(3, u.Skill.Trigger.Count);
            Assert.Equal(2m, u.Skill.Trigger.Range);
            Assert.Equal("self_circle", u.Skill.Preview.Shape);
            var it = SpecFactory.ToItemSpec(c, "ミナ", "abc:123");
            Assert.Equal(2, it.Stats.Speed);
            Assert.Equal(-1, it.Stats.Hp);
            Assert.Equal(new[] { "on_attack" }, it.Hooks.ToArray());
        }

        [Theory]
        [InlineData("stats: { hp: 4, atk: 7, range: 5, speed: 4 }", "stats: { hp: 4, atk: 7, range: 5, speed: 5 }", "stat_budget")]
        [InlineData("stats: { hp: 4, atk: 7, range: 5, speed: 4 }", "stats: { hp: 11, atk: 1, range: 4, speed: 4 }", "stat_range")]
        [InlineData("value: 120 }", "value: 1200 }", "param_range")]
        [InlineData("value: 2 }", "value: 2.125 }", "param_decimals")]
        [InlineData("type: power", "type: magic", "param_type")]
        [InlineData("kind: enemies_at_least, count: 3", "kind: enemies_at_least, count: 1", "trigger_count")]
        [InlineData("kind: enemies_at_least", "kind: whenever", "trigger_kind")]
        [InlineData("name: 氷の魔導士ミナ", "name: 氷の魔導士ミナ氷の魔導士ミナ氷の魔導士ミナ", "name_len")]
        [InlineData("schema: 1", "schema: 2", "schema")]
        [InlineData("skill:", "color: red\nskill:", "unknown_key")]
        public void UnitYamlErrors(string from, string to, string code)
        {
            var dir = NewStudent("mina", d =>
            {
                var p = Path.Combine(d, "unit", "unit.yaml");
                var t = File.ReadAllText(p);
                Assert.Contains(from, t);
                int i = t.IndexOf(from, StringComparison.Ordinal);
                File.WriteAllText(p, t.Substring(0, i) + to + t.Substring(i + from.Length));
            });
            Assert.Contains(code, StudentCodes(dir));
        }

        [Theory]
        [InlineData("stats: { speed: 2, hp: -1 }", "stats: { speed: 4, hp: 3 }", "delta_range")]
        [InlineData("stats: { speed: 2, hp: -1 }", "stats: { speed: 3, hp: 2 }", "delta_sum")]
        [InlineData("hooks: [on_attack]", "hooks: [on_attack, on_timer]", "timer")]
        [InlineData("hooks: [on_attack]", "hooks: [on_magic]", "hook_unknown")]
        [InlineData("hooks: [on_attack]", "hooks: [on_attack, on_attack]", "hook_dup")]
        public void ItemYamlErrors(string from, string to, string code)
        {
            var dir = NewStudent("mina", d =>
            {
                var p = Path.Combine(d, "item", "item.yaml");
                File.WriteAllText(p, File.ReadAllText(p).Replace(from, to));
            });
            Assert.Contains(code, StudentCodes(dir));
        }

        [Fact]
        public void MissingFilesAndBadIds()
        {
            Assert.Contains("tests_missing", StudentCodes(NewStudent("mina", d => File.Delete(Path.Combine(d, "tests", "test_ice.lua")))));
            Assert.Contains("missing", StudentCodes(NewStudent("mina", d => File.Delete(Path.Combine(d, "unit", "card.md")))));
            Assert.Contains("student_id", StudentCodes(NewStudent("Mina")));
            Assert.Contains("id_mismatch", StudentCodes(NewStudent("mina", d => File.WriteAllText(Path.Combine(d, "student.yaml"), "schema: 1\nid: ken\navatar: { source: none }\n"))));
            Assert.Contains("avatar", StudentCodes(NewStudent("mina", d => File.WriteAllText(Path.Combine(d, "student.yaml"), "schema: 1\nid: mina\navatar: { source: vroid_hub }\n"))));
        }

        // ------------------------------------------------------------------ card templates

        [Fact]
        public void CardTemplateRendersEveryPlaceholderKind()
        {
            var ctx = new CardContext
            {
                Params = new Dictionary<string, decimal> { ["radius"] = 2, ["slow_sec"] = 2.5m, ["slow_pct"] = 40 },
                Stats = new StatBlock(4, 7, 5, 4), CooldownLevel = 4, CooldownProvisional = true,
                UnitName = "氷の魔導士ミナ", SkillName = "氷の輪", Author = "ミナ",
            };
            var r = CardRenderer.Render("{{unit.name}} 体力{{value.hp}} 攻撃{{value.atk}} 射程{{value.range}} 速さ{{value.speed}} {{stat.atk}} 「{{skill.name}}」{{cooldown}} {{P.radius}}マス {{P.slow_sec}}秒 {{P.slow_pct}}% {{ author }}", ctx);
            Assert.Empty(r.Unresolved);
            Assert.Equal("氷の魔導士ミナ 体力300 攻撃26 射程2.25マス 速さ1.2秒 7 「氷の輪」クールダウン Lv.4（仮） 2マス 2.5秒 40% ミナ", r.Text);
            Assert.Equal(new[] { "radius", "slow_sec", "slow_pct" }, r.UsedParams.ToArray());
        }

        [Fact]
        public void ItemCardAndUnresolvedPlaceholders()
        {
            var ctx = new CardContext { IsItem = true, Stats = new StatBlock(-1, 0, 0, 2), PriceGold = 230, Author = "ケン", ItemName = "疾風の靴", TimerSec = 5 };
            var r = CardRenderer.Render("{{item.name}} 速さ{{stat.speed}} 体力{{stat.hp}} {{price}} 作：{{author}} {{timer}}秒 {{P.nope}} {{value.hp}} {{cooldown}}", ctx);
            Assert.Equal(new[] { "P.nope", "value.hp" }, r.Unresolved.ToArray());
            Assert.StartsWith("疾風の靴 速さ+2 体力-1 230G 作：ケン 5秒", r.Text);
            Assert.Contains("未投票", r.Text); // cooldown never shows seconds
        }

        [Fact]
        public void DefaultUnitIsMinarai()
        {
            var u = SpecFactory.DefaultUnit("s07", "", 300);
            Assert.True(u.DefaultUnit);
            Assert.Equal("見習い", u.Name);
            Assert.Equal(200m, u.Skill.Params["power"]);
            Assert.Equal(5, u.Stats.Atk);
        }
    }
}
