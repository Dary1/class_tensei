using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Tensei.Gates;

/// <summary>Card template renderer (20-lua-api §10). The gate renders with "未投票" for votes it cannot know; the server
/// renders the same templates with the real levels (and switches to the shared Tensei.Content renderer once it lands).</summary>
public sealed class CardRenderer
{
    static readonly Regex Placeholder = new(@"\{\{[ \t]*([^{}\n]*?)[ \t]*\}\}");
    readonly UnitData? unit;
    readonly ItemData? item;
    readonly GateRules rules;
    readonly Catalogue cat;
    readonly string author;

    public CardRenderer(UnitData? unit, ItemData? item, GateRules rules, Catalogue cat, string author)
    { this.unit = unit; this.item = item; this.rules = rules; this.cat = cat; this.author = author; }

    public static string Num(decimal v)
    {
        v = decimal.Round(v, 2);
        return v == decimal.Truncate(v) ? ((long)v).ToString(CultureInfo.InvariantCulture)
            : v.ToString("0.##", CultureInfo.InvariantCulture);
    }

    public string Value(string key, int points)
    {
        var (b, per, min) = rules.StatFormula[key];
        long raw = b + (long)per * points;
        if (min.HasValue) raw = Math.Max(raw, min.Value);
        return key switch
        {
            "range" => Num(raw / 1000m) + "マス",
            "speed" => Num(raw / 20m) + "秒",
            _ => raw.ToString(CultureInfo.InvariantCulture),
        };
    }

    /// <summary>Resolves one placeholder; null = unknown (gate error with the reason in <paramref name="why"/>).</summary>
    public string? Resolve(string key, bool isItemCard, out string why)
    {
        why = "";
        var parms = isItemCard ? item?.Params : unit?.Params;
        if (key.StartsWith("P.", StringComparison.Ordinal))
        {
            var p = parms?.FirstOrDefault(x => x.Name == key[2..]);
            if (p == null) { why = $"パラメータ {key[2..]} は {(isItemCard ? "item.yaml" : "unit.yaml")} にありません"; return null; }
            return Num(p.Value);
        }
        if (key.StartsWith("stat.", StringComparison.Ordinal) || key.StartsWith("value.", StringComparison.Ordinal))
        {
            var k = key[(key.IndexOf('.') + 1)..];
            if (k is not ("hp" or "atk" or "range" or "speed")) { why = "ステータスは hp, atk, range, speed です"; return null; }
            if (isItemCard)
            {
                if (key.StartsWith("value.", StringComparison.Ordinal)) { why = "アイテムのカードでは {{stat.〜}}（増減の点数）を使ってください"; return null; }
                var d = item?.Stats.GetValueOrDefault(k) ?? 0;
                return d > 0 ? "+" + d : d.ToString(CultureInfo.InvariantCulture);
            }
            if (unit == null || !unit.Stats.TryGetValue(k, out var pts)) { why = "unit.yaml の stats が読めません"; return null; }
            return key.StartsWith("stat.", StringComparison.Ordinal) ? pts.ToString(CultureInfo.InvariantCulture) : Value(k, pts);
        }
        if (key.StartsWith("effect.", StringComparison.Ordinal))
        {
            if (cat.Effects.TryGetValue(key[7..], out var ja)) return ja;
            why = $"効果「{key[7..]}」はライブラリにありません"; return null;
        }
        if (key.StartsWith("shape.", StringComparison.Ordinal))
        {
            if (cat.Shapes.TryGetValue(key[6..], out var ja)) return ja;
            why = $"範囲「{key[6..]}」はライブラリにありません"; return null;
        }
        switch (key)
        {
            case "cooldown": return "クールダウン 未投票";
            case "price": return "未投票";
            case "author": return author;
            case "unit.name": return unit?.Name ?? "";
            case "skill.name": return unit?.SkillName ?? "";
            case "item.name": return item?.Name ?? "";
            case "timer":
                if (isItemCard && item?.TimerSec is { } t) return t.ToString(CultureInfo.InvariantCulture);
                why = "{{timer}} は on_timer を使うアイテムのカードだけで使えます"; return null;
        }
        why = $"「{{{{{key}}}}}」という差し込みはありません";
        return null;
    }

    public sealed record Rendered(string Text, string Literal, List<(string Key, int Line)> Keys);

    /// <summary>Renders; reports unresolved placeholders as errors. <c>Literal</c> = template text outside placeholders.</summary>
    public Rendered Render(string template, bool isItemCard, GateResult r, string rel)
    {
        var keys = new List<(string, int)>();
        var lit = new StringBuilder();
        int last = 0;
        var outText = Placeholder.Replace(template, m =>
        {
            int line = LineOf(template, m.Index);
            keys.Add((m.Groups[1].Value, line));
            var v = Resolve(m.Groups[1].Value, isItemCard, out var why);
            if (v == null) r.Error(rel, line, $"差し込み {m.Value} が使えません: {why}。");
            return v ?? m.Value;
        });
        foreach (Match m in Placeholder.Matches(template))
        {
            lit.Append(template, last, m.Index - last).Append('\u0000');
            last = m.Index + m.Length;
        }
        lit.Append(template, last, template.Length - last);
        var literal = lit.ToString();
        foreach (var bad in new[] { "{{", "}}" })
        {
            int idx = literal.IndexOf(bad, StringComparison.Ordinal);
            if (idx >= 0) r.Error(rel, LineOf(literal, idx), $"「{bad}」の対応がとれていません（{{{{名前}}}} の形にしてください）。");
        }
        return new Rendered(outText, literal, keys);
    }

    static int LineOf(string s, int index) => s.AsSpan(0, index).Count('\n') + 1;
}

/// <summary>Gate 3 「説明文と設計データの一致チェック」, exact rules of 60-pr-gates §3.1.</summary>
public static class CardGate
{
    static readonly Regex Digit = new("[0-9０-９]");

    public static GateResult Run(string repoRoot, string author, GateRules rules, Catalogue cat)
    {
        var r = new GateResult("card") { Kind = "content" };
        var load = new GateResult("load");     // loading problems belong to gate 1; here we only need the data
        var f = StudentFolder.Load(repoRoot, author, load, rules, cat);
        string Rel(string s) => $"content/students/{author}/{s}";
        if (f.Unit == null || f.Item == null)
        {
            r.Error("", 0, "unit.yaml / item.yaml が読めないため確認できません（ゲート1を先に直してください）。");
            return r;
        }
        var renderer = new CardRenderer(f.Unit, f.Item, rules, cat, author);
        var detail = new StringBuilder();

        void CheckCard(string? template, bool isItem, string sub, string luaSub, string? lua, List<Param> declared)
        {
            if (template == null) { r.Error(Rel(sub), 0, "カードのファイルがありません。"); return; }
            // Rule 1: render; every {{…}} resolves.
            var rendered = renderer.Render(template, isItem, r, Rel(sub));
            // Rule 2: no digits outside placeholders.
            var lines = rendered.Literal.Split('\n');
            for (int i = 0; i < lines.Length; i++)
                if (Digit.Match(lines[i]) is { Success: true } m)
                    r.Error(Rel(sub), i + 1, $"説明文に数字「{m.Value}」がそのまま書かれています。数値は {{{{P.名前}}}} などの差し込みで書いてください。");
            // Rule 3 (card side): every declared param appears as {{P.name}}.
            var used = rendered.Keys.Where(k => k.Key.StartsWith("P.", StringComparison.Ordinal)).Select(k => k.Key[2..]).ToHashSet();
            foreach (var p in declared.Where(p => !used.Contains(p.Name)))
                r.Error(Rel(sub), 0, $"パラメータ {p.Name} がカードに出てきません。{{{{P.{p.Name}}}}} で説明に入れてください。");
            // Rule 5: required placeholders.
            var keys = rendered.Keys.Select(k => k.Key).ToHashSet();
            if (isItem)
            {
                if (!keys.Contains("author")) r.Error(Rel(sub), 0, "アイテムのカードには作者のサイン {{author}} を入れてください。");
                if (!keys.Contains("price")) r.Error(Rel(sub), 0, "アイテムのカードには値段 {{price}} を入れてください。");
            }
            else if (!keys.Contains("cooldown")) r.Error(Rel(sub), 0, "ユニットのカードにはクールダウン {{cooldown}} を入れてください。");
            // Rule 6: names via placeholders, not hard-coded copies.
            var nameKey = isItem ? "item.name" : "skill.name";
            var nameVal = isItem ? f.Item!.Name : f.Unit!.SkillName;
            if (!keys.Contains(nameKey)) r.Error(Rel(sub), 0, $"名前は {{{{{nameKey}}}}} で差し込んでください。");
            if (nameVal.Length >= 2 && rendered.Literal.Contains(nameVal, StringComparison.Ordinal))
                r.Error(Rel(sub), 0, $"名前「{nameVal}」が直接書かれています。{{{{{nameKey}}}}} で差し込んでください（名前を変えたときにずれないように）。");
            // Rule 3 (Lua side) + rule 4.
            if (lua != null) CheckLua(r, Rel(luaSub), lua, declared);
            else if (declared.Count > 0) r.Error(Rel(luaSub), 0, "パラメータがあるのに Lua ファイルがありません。");
            detail.Append("<details><summary>").Append(isItem ? "アイテム" : "ユニット").Append("のカード（数値を差し込んだ表示）</summary>\n\n")
                  .Append(rendered.Text.Trim()).Append("\n\n</details>\n\n");
        }

        CheckCard(f.UnitCard, false, "unit/card.md", "unit/skill.lua", f.SkillLua, f.Unit.Params);
        CheckCard(f.ItemCard, true, "item/card.md", "item/item.lua", f.ItemLua, f.Item.Params);
        r.DetailMarkdown = detail.ToString();
        if (r.Ok) r.Notes.Add("カードの数値はすべて差し込みで、データとLuaのパラメータが一致しています。");
        return r;
    }

    /// <summary>Rule 3 (Lua) and rule 4: P.name used ⇔ declared; numeric literals only 0 and 1 unless `-- number-ok`.</summary>
    public static void CheckLua(GateResult r, string rel, string lua, List<Param> declared)
    {
        var lex = new LuaLexer(lua);
        if (lex.Error != null) { r.Error(rel, lex.ErrorLine, "Luaが読めません（ゲート1を先に直してください）。"); return; }
        var uses = lex.ParamUses();
        var declaredNames = declared.Select(p => p.Name).ToHashSet();
        foreach (var (name, line) in uses.Where(u => !declaredNames.Contains(u.Name)))
            r.Error(rel, line, $"P.{name} はデータ（yaml の params）にありません。");
        var usedNames = uses.Select(u => u.Name).ToHashSet();
        foreach (var p in declared.Where(p => !usedNames.Contains(p.Name)))
            r.Error(rel, 0, $"パラメータ {p.Name} が Lua で使われていません（P.{p.Name}）。説明と動きがずれていませんか？");
        foreach (var t in lex.Tokens.Where(t => t.Kind == TokKind.Number))
        {
            if (IsZeroOrOne(t.Text)) continue;
            if (lex.LineComments.TryGetValue(t.Line, out var c) && c == "number-ok") continue;
            r.Error(rel, t.Line, $"Lua に数値「{t.Text}」が直接書かれています。数値はデータの params に入れて P.名前 で使ってください（0 と 1 はそのままでOK）。");
        }
    }

    static bool IsZeroOrOne(string text) =>
        decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && (v == 0m || v == 1m)
        && !text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
}
