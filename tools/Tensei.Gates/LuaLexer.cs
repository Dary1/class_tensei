namespace Tensei.Gates;

public enum TokKind { Name, Keyword, Number, String, Symbol }

public sealed record Token(TokKind Kind, string Text, int Line, string? StringValue = null);

/// <summary>A Lua 5.2 tokenizer (gate 3 rule 4 must not be a regex: numbers inside strings/comments do not count).
/// Also records comments per line so <c>-- number-ok</c> can be honoured.</summary>
public sealed class LuaLexer
{
    static readonly HashSet<string> Keywords = new()
    {
        "and", "break", "do", "else", "elseif", "end", "false", "for", "function", "goto", "if", "in", "local", "nil",
        "not", "or", "repeat", "return", "then", "true", "until", "while",
    };

    public List<Token> Tokens { get; } = new();
    /// <summary>Line → text of a comment that ends that line (line comments only).</summary>
    public Dictionary<int, string> LineComments { get; } = new();
    public string? Error { get; private set; }
    public int ErrorLine { get; private set; }

    readonly string s;
    int i, line = 1;

    public LuaLexer(string source)
    {
        s = source;
        try { Lex(); }
        catch (LexException e) { Error = e.Message; ErrorLine = e.Line; }
    }

    sealed class LexException(string msg, int line) : Exception(msg) { public int Line { get; } = line; }

    char Peek(int k = 0) => i + k < s.Length ? s[i + k] : '\0';

    void Lex()
    {
        while (i < s.Length)
        {
            char c = s[i];
            if (c == '\n') { line++; i++; continue; }
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '-' && Peek(1) == '-')
            {
                int startLine = line;
                i += 2;
                int lvl = LongBracketLevel();
                if (lvl >= 0) { ReadLongBracket(lvl); continue; }
                int st = i;
                while (i < s.Length && s[i] != '\n') i++;
                LineComments[startLine] = s[st..i].Trim();
                continue;
            }
            if (char.IsLetter(c) || c == '_')
            {
                int st = i;
                while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '_')) i++;
                var w = s[st..i];
                Tokens.Add(new Token(Keywords.Contains(w) ? TokKind.Keyword : TokKind.Name, w, line));
                continue;
            }
            if (char.IsDigit(c) || (c == '.' && char.IsDigit(Peek(1))))
            {
                Tokens.Add(new Token(TokKind.Number, ReadNumber(), line));
                continue;
            }
            if (c == '"' || c == '\'')
            {
                int st = line;
                Tokens.Add(new Token(TokKind.String, "\"…\"", st, ReadQuoted(c)));
                continue;
            }
            if (c == '[')
            {
                int lvl = LongBracketLevel();
                if (lvl >= 0)
                {
                    int st = line;
                    Tokens.Add(new Token(TokKind.String, "[[…]]", st, ReadLongBracket(lvl)));
                    continue;
                }
            }
            // symbols (longest match)
            string[] syms = { "...", "..", "==", "~=", "<=", ">=", "::", "//", ">>", "<<" };
            var sym = syms.FirstOrDefault(x => string.CompareOrdinal(s, i, x, 0, x.Length) == 0);
            if (sym != null) { Tokens.Add(new Token(TokKind.Symbol, sym, line)); i += sym.Length; continue; }
            Tokens.Add(new Token(TokKind.Symbol, c.ToString(), line));
            i++;
        }
    }

    /// <summary>At '[': returns level of a long bracket opener <c>[==[</c> and consumes it; else -1.</summary>
    int LongBracketLevel()
    {
        if (Peek() != '[') return -1;
        int k = 1;
        while (Peek(k) == '=') k++;
        if (Peek(k) != '[') return -1;
        i += k + 1;
        return k - 1;
    }

    string ReadLongBracket(int level)
    {
        var close = "]" + new string('=', level) + "]";
        int st = i, startLine = line;
        int end = s.IndexOf(close, i, StringComparison.Ordinal);
        if (end < 0) throw new LexException("長い文字列またはコメント（[[ ]]）が閉じていません", startLine);
        for (int k = i; k < end; k++) if (s[k] == '\n') line++;
        i = end + close.Length;
        return s[st..end];
    }

    string ReadQuoted(char q)
    {
        int startLine = line;
        i++;
        var sb = new System.Text.StringBuilder();
        while (true)
        {
            if (i >= s.Length || s[i] == '\n') throw new LexException("文字列の \" が閉じていません", startLine);
            char c = s[i];
            if (c == q) { i++; return sb.ToString(); }
            if (c == '\\')
            {
                i++;
                if (i >= s.Length) throw new LexException("文字列の \" が閉じていません", startLine);
                char e = s[i];
                if (e == '\n') line++;
                sb.Append(e switch { 'n' => '\n', 't' => '\t', _ => e });
                i++;
                continue;
            }
            sb.Append(c);
            i++;
        }
    }

    string ReadNumber()
    {
        int st = i;
        if (Peek() == '0' && (Peek(1) == 'x' || Peek(1) == 'X'))
        {
            i += 2;
            while (Uri.IsHexDigit(Peek()) || Peek() == '.') i++;
            if (Peek() == 'p' || Peek() == 'P')
            {
                i++;
                if (Peek() == '+' || Peek() == '-') i++;
                while (char.IsDigit(Peek())) i++;
            }
            return s[st..i];
        }
        while (char.IsDigit(Peek()) || Peek() == '.') i++;
        if (Peek() == 'e' || Peek() == 'E')
        {
            i++;
            if (Peek() == '+' || Peek() == '-') i++;
            while (char.IsDigit(Peek())) i++;
        }
        return s[st..i];
    }

    /// <summary>Global function definitions at any nesting: <c>function name(</c> not preceded by <c>local</c>,
    /// plus <c>name = function</c> at statement level. Good enough for hooks/cast detection.</summary>
    public HashSet<string> GlobalFunctions()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        for (int k = 0; k < Tokens.Count; k++)
        {
            var t = Tokens[k];
            if (t.Kind == TokKind.Keyword && t.Text == "function" && k + 2 < Tokens.Count &&
                Tokens[k + 1].Kind == TokKind.Name && Tokens[k + 2].Text == "(" &&
                !(k > 0 && Tokens[k - 1].Text == "local"))
                set.Add(Tokens[k + 1].Text);
            if (t.Kind == TokKind.Name && k + 2 < Tokens.Count && Tokens[k + 1].Text == "=" &&
                Tokens[k + 2].Text == "function" && !(k > 0 && (Tokens[k - 1].Text == "local" || Tokens[k - 1].Text == "." || Tokens[k - 1].Text == ":")))
                set.Add(t.Text);
        }
        return set;
    }

    /// <summary>Uses of <c>P.name</c> and <c>P["name"]</c> with lines.</summary>
    public List<(string Name, int Line)> ParamUses()
    {
        var list = new List<(string, int)>();
        for (int k = 0; k + 2 < Tokens.Count; k++)
        {
            if (Tokens[k].Kind != TokKind.Name || Tokens[k].Text != "P") continue;
            if (k > 0 && (Tokens[k - 1].Text == "." || Tokens[k - 1].Text == ":")) continue;
            if (Tokens[k + 1].Text == "." && Tokens[k + 2].Kind == TokKind.Name)
                list.Add((Tokens[k + 2].Text, Tokens[k + 2].Line));
            else if (Tokens[k + 1].Text == "[" && Tokens[k + 2].Kind == TokKind.String)
                list.Add((Tokens[k + 2].StringValue ?? "", Tokens[k + 2].Line));
        }
        return list;
    }
}
