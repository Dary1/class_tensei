using System.Text.Json;
using System.Text.Json.Nodes;
using Tensei.Server.Infra;
using Tensei.Server.Services;

namespace Tensei.Server.Avatars;

/// <summary>
/// Teacher's avatar commands (REQ-0014 scope 6–7), Japanese output. Exit codes: 0 ok, 2 usage, 3 rejected/failed.
/// The documented wrapper is `tools/avatars/import_vrm.sh` (runs this against the server's state dir).
/// </summary>
public static class AvatarCli
{
    public static string CredFile => Paths.Expand("~/secrets/class_tensei/vroid_hub_app.json");
    public static string TokenFile => Paths.Expand("~/secrets/class_tensei/vroid_hub_token.json");
    static string PendingFile => Paths.Expand("~/secrets/class_tensei/vroid_hub_pending.json");

    public static async Task<int> RunAsync(IServiceProvider sp, string[] a)
    {
        var store = sp.GetRequiredService<AvatarStore>();
        bool third = a.Contains("--third-party"), pub = a.Contains("--public-consent");
        var pos = a.Skip(2).Where(x => !x.StartsWith("--")).ToList();
        try
        {
            switch (a[1])
            {
                case "check" when pos.Count == 1:
                {
                    var rep = VrmInspector.Inspect(pos[0]);
                    var uses = AvatarPolicy.Evaluate(rep.Meta, consent: true, selfMade: !third, publicConsent: pub);
                    var j = AvatarPolicy.ToJson(rep, uses, !third, pub, AvatarPolicy.Credit(rep.Meta, !third, "（表示名）"));
                    Console.WriteLine("（同意ありと仮定した確認です）");
                    Console.Write(AvatarStore.Text(j));
                    return rep.Ok ? 0 : 3;
                }
                case "import" when pos.Count == 2:
                {
                    var r = store.Import(pos[0], File.ReadAllBytes(pos[1]), Path.GetFileName(pos[1]), !third, pub);
                    Console.Write(AvatarStore.Text(r.Json));
                    Console.WriteLine(r.Stored ? $"取り込みました: {store.VrmPath(pos[0])}" : "取り込みませんでした（エラーを直して再提出してもらってください）。");
                    return r.Stored ? 0 : 3;
                }
                case "report" when pos.Count == 1:
                {
                    var j = store.Report(pos[0]);
                    if (j == null) { Console.WriteLine("この生徒のアバターはまだ取り込まれていません。"); return 3; }
                    Console.Write(AvatarStore.Text(j));
                    return 0;
                }
                case "remove" when pos.Count == 1:
                    Console.WriteLine(store.Remove(pos[0]) ? "削除しました。" : "ありませんでした。");
                    return 0;
                case "vroid-login":
                {
                    var c = Creds();
                    var p = VroidHubClient.NewPkce();
                    WritePrivate(PendingFile, JsonSerializer.Serialize(new { verifier = p.Verifier, challenge = p.Challenge, state = p.State }));
                    Console.WriteLine("次のURLを先生のブラウザで開き、VRoid Hub にログインして許可してください。");
                    Console.WriteLine("許可後に移動した先のURL（code= と state= を含む）を `avatar vroid-code '<URL>'` に渡します。");
                    Console.WriteLine(new VroidHubClient(Transport(), c, TokenFile).AuthorizeUrl(p));
                    return 0;
                }
                case "vroid-code" when pos.Count == 1:
                {
                    var c = Creds();
                    if (!File.Exists(PendingFile)) { Console.WriteLine("先に `avatar vroid-login` を実行してください。"); return 3; }
                    var pj = JsonNode.Parse(File.ReadAllText(PendingFile))!;
                    var p = new VroidHubClient.Pkce(pj["verifier"]!.GetValue<string>(), pj["challenge"]!.GetValue<string>(), pj["state"]!.GetValue<string>());
                    string code = pos[0], state = p.State;
                    if (pos[0].Contains("code="))
                    {
                        var q = System.Web.HttpUtility.ParseQueryString(new Uri(pos[0]).Query);
                        code = q["code"] ?? ""; state = q["state"] ?? "";
                    }
                    await new VroidHubClient(Transport(), c, TokenFile).ExchangeCodeAsync(code, p, state);
                    File.Delete(PendingFile);
                    Console.WriteLine("VRoid Hub と連携しました。");
                    return 0;
                }
                case "vroid-fetch" when pos.Count == 2:
                {
                    var bytes = await new VroidHubClient(Transport(), Creds(), TokenFile).DownloadAsync(pos[1]);
                    var r = store.Import(pos[0], bytes, $"vroid-hub-{pos[1]}.vrm", !third, pub);
                    Console.Write(AvatarStore.Text(r.Json));
                    return r.Stored ? 0 : 3;
                }
            }
        }
        catch (Exception e) when (e is VroidHubException or ArgumentException or IOException)
        {
            Console.WriteLine("エラー: " + e.Message);
            return 3;
        }
        Console.Error.WriteLine("usage: avatar check FILE | import ID FILE [--third-party] [--public-consent] | report ID | remove ID | vroid-login | vroid-code URL | vroid-fetch ID MODEL_ID");
        return 2;
    }

    static VroidHubCredentials Creds() => VroidHubCredentials.Load(CredFile)
        ?? throw new VroidHubException($"VRoid Hub のアプリ情報がありません（{CredFile}）。docs/guides の手順でアプリを登録し、資格情報ファイルを置いてください。");

    static IVroidHubTransport Transport() => new HttpVroidHubTransport(HttpVroidHubTransport.CreateHttpClient());

    static void WritePrivate(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
