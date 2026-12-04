using System;
using System.IO;
using System.Linq;
using Tensei.Content;
using Xunit;

namespace Tensei.Library.Tests
{
    /// <summary>Student test API (20-lua-api §8) through the file-based runner (tensei-cli test, gate 4).</summary>
    public class StudentRunnerTests
    {
        internal static string NewContent()
        {
            var root = Path.Combine(Path.GetTempPath(), "tensei-runner-" + Guid.NewGuid().ToString("N"), "content");
            Directory.CreateDirectory(Path.Combine(root, "test", "maps"));
            File.WriteAllText(Path.Combine(root, "test", "test_rules.yaml"), "schema: 1\ncooldown_seconds_all_levels: 6\n");
            var open = LK.Straight(); open.Id = "test_open"; open.Name = "ひろば";
            File.WriteAllText(Path.Combine(root, "test", "maps", "test_open.yaml"), StageYaml.Write(open));
            var tank = Path.Combine(root, "test", "allies", "test_tank", "unit");
            Directory.CreateDirectory(tank);
            File.WriteAllText(Path.Combine(tank, "unit.yaml"), "schema: 1\nname: テスト盾\nstats: { hp: 9, atk: 3, range: 3, speed: 5 }\nskill:\n  name: 挑発\n  trigger: { kind: enemy_in_range }\n  params:\n    sec: { type: seconds, value: 3 }\n");
            File.WriteAllText(Path.Combine(tank, "skill.lua"), "function cast(me) me:taunt(me:area('self_circle', { radius = 2 }), { sec = P.sec }) end\n");
            return root;
        }

        internal static string NewStudent(string content, string tests, string itemLua = null)
        {
            var dir = Path.Combine(content, "students", "mina");
            Directory.CreateDirectory(Path.Combine(dir, "unit"));
            Directory.CreateDirectory(Path.Combine(dir, "tests"));
            File.WriteAllText(Path.Combine(dir, "student.yaml"), "schema: 1\nid: mina\navatar: { source: none }\n");
            File.WriteAllText(Path.Combine(dir, "unit", "unit.yaml"),
                "schema: 1\nname: 氷の魔導士ミナ\nstats: { hp: 4, atk: 7, range: 5, speed: 4 }\nskill:\n  name: 氷の輪\n  trigger: { kind: enemies_at_least, count: 3, range: 2 }\n" +
                "  params:\n    radius: { type: cells, value: 2 }\n    power: { type: power, value: 120 }\n    slow_pct: { type: percent, value: 40 }\n    slow_sec: { type: seconds, value: 3 }\n");
            File.WriteAllText(Path.Combine(dir, "unit", "skill.lua"),
                "function cast(me)\n  local foes = me:area(\"self_circle\", { radius = P.radius })\n  me:damage(foes, { power = P.power })\n  me:slow(foes, { pct = P.slow_pct, sec = P.slow_sec })\nend\n");
            File.WriteAllText(Path.Combine(dir, "unit", "card.md"), "# {{unit.name}}\n");
            if (itemLua != null)
            {
                Directory.CreateDirectory(Path.Combine(dir, "item"));
                File.WriteAllText(Path.Combine(dir, "item", "item.yaml"), "schema: 1\nname: 氷の指輪\nstats: { atk: 1 }\nhooks: [on_attack]\nparams:\n  power: { type: power, value: 30 }\n");
                File.WriteAllText(Path.Combine(dir, "item", "item.lua"), itemLua);
                File.WriteAllText(Path.Combine(dir, "item", "card.md"), "作：{{author}}\n");
            }
            File.WriteAllText(Path.Combine(dir, "tests", "test_ice.lua"), tests);
            return dir;
        }

        private const string GoodTests = @"function test_slow_hits_enemy()
  local W = test.world{ map = ""test_open"" }
  local me = W:me{ x = 5.5, y = 5.5 }
  local e = W:enemy{ type = ""dummy"", x = 6.5, y = 5.5 }
  W:cast(me)
  W:run(0.5)
  expect.lt(e.hp, e.max_hp, ""ダメージが入っていない"")
  expect.has(e, ""slow"")
  expect.no_error(W)
end

function test_with_tank_ally()
  local W = test.world{ map = ""test_open"" }
  local me = W:me{ x = 5.5, y = 5.5, items = { ""self"" } }
  local tank = W:ally{ template = ""test_tank"", x = 6.5, y = 6.5 }
  local e = W:enemy{ type = ""grunt"", x = 7.5, y = 5.5 }
  W:fire(me, ""on_attack"", e)
  expect.eq(#W:events(""skill_cast""), 0)
  W:run(1)
  expect.truthy(tank.alive)
  expect.near(me.range, 2.25, 0.001)
  expect.no_error(W)
end
";

        [Fact]
        public void PassingTestsMeetGateFour()
        {
            var content = NewContent();
            var dir = NewStudent(content, GoodTests, "function on_attack(me, t) me:damage(t, { power = P.power }) end\n");
            var errs = StudentFolder.Validate(StudentFolder.Load(dir).Value, Tensei.Core.RulesConfig.CreateDefault());
            Assert.Empty(errs.Select(e => e.ToString()));
            var r = StudentTests.Run(dir, content);
            Assert.True(r.GateOk, r.ToJapaneseText());
            Assert.Equal(2, r.Passed);
            Assert.True(r.CastCovered);
            Assert.Empty(r.HooksMissing);
            Assert.Contains("○ test_slow_hits_enemy", r.ToJapaneseText());
            Assert.Contains("ゲート4を通ります", r.ToJapaneseText());
        }

        [Fact]
        public void FailingAssertionGivesJapaneseMessageWithLine()
        {
            var content = NewContent();
            var dir = NewStudent(content, "function test_wrong()\n  local W = test.world{}\n  local me = W:me{ x = 5.5, y = 5.5 }\n  local e = W:enemy{ type = \"dummy\", x = 6.5, y = 5.5 }\n  W:cast(me)\n  expect.eq(e.hp, e.max_hp, \"減っていないはず\")\nend\n");
            var r = StudentTests.Run(dir, content);
            Assert.False(r.GateOk);
            var t = r.Tests.Single();
            Assert.False(t.Passed);
            Assert.Equal(6, t.Line);
            Assert.Contains("減っていないはず", t.Message);
            Assert.Contains("実際: 9969", t.Message); // dummy 10000 − 31
            Assert.Contains("× test_wrong（test_ice.lua 6行目）", r.ToJapaneseText());
        }

        [Fact]
        public void MissingCastAndHookCoverageFailTheGate()
        {
            var content = NewContent();
            var dir = NewStudent(content, "function test_nothing()\n  local W = test.world{}\n  W:me{ x = 5.5, y = 5.5 }\nend\n", "function on_attack(me, t) end\n");
            var r = StudentTests.Run(dir, content);
            Assert.Equal(1, r.Passed);
            Assert.False(r.CastCovered);
            Assert.Equal(new[] { "on_attack" }, r.HooksMissing.ToArray());
            Assert.False(r.GateOk);
            Assert.Contains("W:cast", r.ToJapaneseText());
        }

        [Fact]
        public void RunawayTestIsStoppedAndTestsDoNotShareState()
        {
            var content = NewContent();
            var dir = NewStudent(content, "shared = 0\nfunction test_a() shared = shared + 1; expect.eq(shared, 1) end\nfunction test_b() shared = shared + 1; expect.eq(shared, 1) end\nfunction test_loop() while true do end end\n");
            var r = StudentTests.Run(dir, content);
            Assert.True(r.Tests.Single(t => t.Name == "test_a").Passed);
            Assert.True(r.Tests.Single(t => t.Name == "test_b").Passed);
            Assert.Contains("処理が長すぎます", r.Tests.Single(t => t.Name == "test_loop").Message);
        }

        [Fact]
        public void CatalogueIsGeneratedAndCommitted()
        {
            var md = Catalogue.Markdown("ja");
            foreach (var e in LibraryRegistry.Default.Effects) Assert.Contains("`" + e.Name + "`", md);
            Assert.Contains("〈power：1〜1000%（攻撃力）〉", md);
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            while (d != null && !File.Exists(Path.Combine(d.FullName, "Tensei.sln"))) d = d.Parent;
            var committed = Path.Combine(d.FullName, "docs", "guides", "effects-ja.md");
            if (Environment.GetEnvironmentVariable("TENSEI_CATALOGUE_WRITE") == "1") { Directory.CreateDirectory(Path.GetDirectoryName(committed)); File.WriteAllText(committed, md); }
            Assert.True(File.Exists(committed), "docs/guides/effects-ja.md missing: run with TENSEI_CATALOGUE_WRITE=1");
            // Gate 4 of a student library PR (REQ-0015): the new effect is in the generated catalogue (asserted above), but the
            // committed handout is teacher-owned (the student may not touch docs/) and is regenerated by the teacher after the merge.
            if (Environment.GetEnvironmentVariable("TENSEI_CATALOGUE_STALE_OK") == "1") return;
            Assert.Equal(md, File.ReadAllText(committed).Replace("\r\n", "\n"));
        }
    }
}
