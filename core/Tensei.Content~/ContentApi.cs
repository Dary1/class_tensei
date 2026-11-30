using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Tensei.Core;
using Tensei.Library;

namespace Tensei.Content
{
    /// <summary>A validation problem in a content file. <see cref="Message"/> is Japanese (shown to students).</summary>
    public sealed class ContentError
    {
        /// <summary>File path relative to the folder / as given.</summary>
        [JsonProperty("file")] public string File { get; set; } = "";
        /// <summary>YAML path, e.g. "skill.params.radius.value" (may be empty).</summary>
        [JsonProperty("path")] public string Path { get; set; } = "";
        /// <summary>Stable machine code, e.g. "stat_budget", "param_range", "lane_not_connected".</summary>
        [JsonProperty("code")] public string Code { get; set; } = "";
        [JsonProperty("message")] public string Message { get; set; } = "";
        [JsonProperty("line", NullValueHandling = NullValueHandling.Ignore)] public int? Line { get; set; }

        public ContentError() { }
        public ContentError(string file, string path, string code, string message, int? line = null)
        { File = file; Path = path; Code = code; Message = message; Line = line; }

        public override string ToString() => File + (Line.HasValue ? ":" + Line.Value : "") + (Path.Length > 0 ? " [" + Path + "]" : "") + " " + Code + ": " + Message;
    }

    /// <summary>Value + errors. <see cref="Value"/> may be partially filled when there are errors.</summary>
    public sealed class ContentResult<T>
    {
        public T Value { get; set; }
        public List<ContentError> Errors { get; } = new List<ContentError>();
        public bool Ok => Errors.Count == 0;
    }

    /// <summary>content/rules/rules.yaml: <c>sim:</c> = RulesConfig, <c>economy:</c> (30-content-format §3).</summary>
    public sealed class RulesFile
    {
        public RulesConfig Sim { get; set; } = RulesConfig.CreateDefault();
        public EconomyConfig Economy { get; set; } = new EconomyConfig();
    }

    /// <summary>Gold economy levers (10-game-rules §13).</summary>
    public sealed class EconomyConfig
    {
        [JsonProperty("start_gold")] public int StartGold { get; set; } = 100;
        [JsonProperty("win_base")] public int WinBase { get; set; } = 100;
        [JsonProperty("win_per_stage")] public int WinPerStage { get; set; } = 20;
        /// <summary>Loss reward = floor(win × loss_pct / 100 / 10) × 10.</summary>
        [JsonProperty("loss_pct")] public int LossPct { get; set; } = 30;
        [JsonProperty("equip_slots")] public int EquipSlots { get; set; } = 3;

        /// <summary>Stage number n = 1…15 (1-1 → 1, 3-5 → 15).</summary>
        public int WinReward(int stageNumber) => WinBase + WinPerStage * (stageNumber - 1);
        public int LossReward(int stageNumber) => WinReward(stageNumber) * LossPct / 100 / 10 * 10;
        /// <summary>"2-3" → 8.</summary>
        public static int StageNumber(string stageId)
        {
            if (stageId == null || stageId.Length != 3 || stageId[1] != '-') throw new FormatException("stage id: " + stageId);
            return (stageId[0] - '1') * 5 + (stageId[2] - '0');
        }
    }

    /// <summary>Loads rules.yaml.</summary>
    public static class RulesYaml
    {
        public static ContentResult<RulesFile> Load(string path) => Parse(System.IO.File.ReadAllText(path), path);
        public static ContentResult<RulesFile> Parse(string yaml, string fileName) => RulesImpl.Parse(yaml, fileName);
    }

    /// <summary>Validation strictness for stage files.</summary>
    public enum StageKind
    {
        /// <summary>Production stage ("1-1"…"3-5"): every rule of 30-content-format §4 incl. act rules.</summary>
        Production,
        /// <summary>Test map / test wave: geometry rules only, any id.</summary>
        Test,
    }

    /// <summary>Stage files (I4, 30-content-format §4).</summary>
    public static class StageYaml
    {
        public static ContentResult<StageSpec> Load(string path) => Parse(System.IO.File.ReadAllText(path), path);
        public static ContentResult<StageSpec> Parse(string yaml, string fileName) => StageImpl.Parse(yaml, fileName);
        /// <summary>All loader validation rules of 30-content-format §4.</summary>
        public static List<ContentError> Validate(StageSpec stage, RulesConfig rules, StageKind kind, string fileName = "") => StageImpl.Validate(stage, rules, kind, fileName);
        /// <summary>Stage as YAML (canonical key order, used by the stage pipeline).</summary>
        public static string Write(StageSpec stage) => StageImpl.Write(stage);
    }

    /// <summary>student.yaml.</summary>
    public sealed class StudentInfo
    {
        public int Schema { get; set; } = 1;
        public string Id { get; set; } = "";
        /// <summary>vroid_hub | vrm_private | vrm_file | none.</summary>
        public string AvatarSource { get; set; } = "none";
        public string VroidHubModelId { get; set; }
        public string AvatarFile { get; set; }
        /// <summary><c>avatar.pose</c> (REQ-0018); the default pose when absent, null when invalid.</summary>
        public AvatarPose Pose { get; set; } = new AvatarPose();
    }

    /// <summary>A declared Lua param (30-content-format §2).</summary>
    public sealed class ParamDef
    {
        public string Name { get; set; } = "";
        /// <summary>cells | power | percent | seconds | count | degrees | number.</summary>
        public string Type { get; set; } = "number";
        public decimal Value { get; set; }
    }

    /// <summary>unit/unit.yaml.</summary>
    public sealed class UnitFile
    {
        public int Schema { get; set; } = 1;
        public string Name { get; set; } = "";
        public StatBlock Stats { get; set; } = new StatBlock();
        public string SkillName { get; set; } = "";
        public TriggerSpec Trigger { get; set; } = new TriggerSpec();
        public List<ParamDef> Params { get; set; } = new List<ParamDef>();
        public PreviewSpec Preview { get; set; }
    }

    /// <summary>item/item.yaml.</summary>
    public sealed class ItemFile
    {
        public int Schema { get; set; } = 1;
        public string Name { get; set; } = "";
        public StatBlock Stats { get; set; } = new StatBlock();
        public List<string> Hooks { get; set; } = new List<string>();
        public int TimerSec { get; set; }
        public List<ParamDef> Params { get; set; } = new List<ParamDef>();
    }

    /// <summary>Everything in content/students/&lt;id&gt;/ (I3).</summary>
    public sealed class StudentContent
    {
        public string Id { get; set; } = "";
        public string Dir { get; set; } = "";
        public StudentInfo Student { get; set; }
        public UnitFile Unit { get; set; }
        public string SkillLua { get; set; }
        public string UnitCard { get; set; }
        /// <summary>Null when the student has no item folder.</summary>
        public ItemFile Item { get; set; }
        public string ItemLua { get; set; }
        public string ItemCard { get; set; }
        /// <summary>tests/*.lua: file name → source, ordinal order.</summary>
        public SortedList<string, string> Tests { get; set; } = new SortedList<string, string>(StringComparer.Ordinal);
    }

    /// <summary>Student folder loader + validator (schema, budget, ranges, hooks list; gate 1).</summary>
    public static class StudentFolder
    {
        /// <summary>Loads YAML/Lua/card files; parse errors go into the result.</summary>
        public static ContentResult<StudentContent> Load(string dir) => StudentImpl.Load(dir);
        /// <summary>Every rule of 30-content-format §2 incl. Lua compile in the sandbox and hooks == item.lua functions.</summary>
        public static List<ContentError> Validate(StudentContent c, RulesConfig rules) => StudentImpl.Validate(c, rules);
    }

    /// <summary>Builds bundle specs from loaded content (server, tools, tests).</summary>
    public static class SpecFactory
    {
        /// <summary>UnitSpec for a bundle. <paramref name="cooldownTicks"/> comes from the hidden table (prod) or test rules.</summary>
        public static UnitSpec ToUnitSpec(StudentContent c, string nickname, string revision, int cooldownTicks, IList<string> equipped) => StudentImpl.ToUnitSpec(c, nickname, revision, cooldownTicks, equipped);
        public static ItemSpec ToItemSpec(StudentContent c, string authorNickname, string revision) => StudentImpl.ToItemSpec(c, authorNickname, revision);
        /// <summary>The default unit 「見習い」 (10-game-rules §4) for a student without approved content.</summary>
        public static UnitSpec DefaultUnit(string studentId, string nickname, int cooldownTicks) => StudentImpl.DefaultUnit(studentId, nickname, cooldownTicks);
    }

    /// <summary>Inputs for rendering a card template (20-lua-api §10).</summary>
    public sealed class CardContext
    {
        /// <summary>true = item card (stat placeholders render deltas as signed numbers).</summary>
        public bool IsItem { get; set; }
        public Dictionary<string, decimal> Params { get; set; } = new Dictionary<string, decimal>();
        /// <summary>Allocated points (unit) or deltas (item).</summary>
        public StatBlock Stats { get; set; } = new StatBlock();
        /// <summary>Voted cooldown level 1…10 or null (未投票).</summary>
        public int? CooldownLevel { get; set; }
        public bool CooldownProvisional { get; set; }
        /// <summary>Price in gold or null (未投票).</summary>
        public int? PriceGold { get; set; }
        public string Author { get; set; } = "";
        public string UnitName { get; set; } = "";
        public string SkillName { get; set; } = "";
        public string ItemName { get; set; } = "";
        public int TimerSec { get; set; }
        public RulesConfig Rules { get; set; } = RulesConfig.CreateDefault();
        /// <summary>Registry for {{effect.x}} / {{shape.x}}; defaults to LibraryRegistry.Default.</summary>
        public LibraryRegistry Registry { get; set; }
    }

    public sealed class CardRenderResult
    {
        public string Text { get; set; } = "";
        /// <summary>Placeholders that did not resolve (gate 3 failure).</summary>
        public List<string> Unresolved { get; } = new List<string>();
        /// <summary>Param names referenced through {{P.x}}.</summary>
        public List<string> UsedParams { get; } = new List<string>();
    }

    /// <summary>Card template renderer (20-lua-api §10), shared by server and gates.</summary>
    public static class CardRenderer
    {
        public static CardRenderResult Render(string template, CardContext ctx) => CardImpl.Render(template, ctx);
    }

    /// <summary>Loads content/test into a <see cref="TestEnvironment"/>.</summary>
    public static class TestEnvironmentLoader
    {
        /// <summary><paramref name="contentRoot"/> = the repo's content/ folder.</summary>
        public static ContentResult<TestEnvironment> Load(string contentRoot) => TestEnvImpl.Load(contentRoot);
    }

    /// <summary>File-based student test runner (tensei-cli test, gate 4, web test page).</summary>
    public static class StudentTests
    {
        public static TestReport Run(string studentDir, string contentRoot, TestRunOptions options = null) => TestEnvImpl.RunStudent(studentDir, contentRoot, options);
    }
}
