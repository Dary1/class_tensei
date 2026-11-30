using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Tensei.Server.Infra;

namespace Tensei.Server.Services;

public sealed record StageFile(string Id, JsonObject Json, string Sha256)
{
    public int Act => Json["act"]?.GetValue<int>() ?? int.Parse(Id[..1]);
    public int Index => Json["index"]?.GetValue<int>() ?? int.Parse(Id[2..]);
    public bool Wall => Json["wall"]?.GetValue<bool>() ?? Index == 5;
    public string Name => Json["name"]?.GetValue<string>() ?? Id;
    public int Number => (Act - 1) * 5 + Index;

    /// <summary>Stage as shown on the board before the wave: never contains `groups` (40-server §12, spec 3.9).</summary>
    public JsonObject Public()
    {
        var o = new JsonObject
        {
            ["id"] = Id, ["name"] = Name, ["act"] = Act, ["index"] = Index, ["wall"] = Wall,
            ["theme"] = Json["theme"]?.DeepClone() ?? "plains", ["map"] = Json["map"]?.DeepClone(),
        };
        return o;
    }
}

/// <summary>Production stages from the private repo (30-content-format §5). Read-only, never served to students.</summary>
public sealed class StageProvider(TenseiOptions opt)
{
    static readonly Regex ProdId = new("^[1-3]-[1-5]$");
    public static readonly string[] Order = Enumerable.Range(1, 3).SelectMany(a => Enumerable.Range(1, 5).Select(i => $"{a}-{i}")).ToArray();

    string Dir(string season) => Path.Combine(opt.PrivatePath, "stages", season);

    public StageFile? Load(string season, string id)
    {
        if (!ProdId.IsMatch(id)) return null;
        var f = Path.Combine(Dir(season), id + ".yaml");
        if (!File.Exists(f)) return null;
        var bytes = File.ReadAllBytes(f);
        var json = Yaml.ToJson(Encoding.UTF8.GetString(bytes)) as JsonObject ?? throw new InvalidDataException($"stage {id}");
        return new StageFile(id, json, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }

    public bool Exists(string season, string id) => Load(season, id) != null;

    public static string? Next(string id)
    {
        var i = Array.IndexOf(Order, id);
        return i < 0 || i + 1 >= Order.Length ? null : Order[i + 1];
    }

    public static string Label(string id) => ProdId.IsMatch(id) ? $"第{id[0]}幕 第{id[2]}ステージ" : id;
}
