using Tensei.FakeCabinet;

// Fake cabinet (80-test-strategy §4): dotnet Tensei.FakeCabinet.dll --server http://127.0.0.1:8920 --token-file F
//   [--hash-mismatch] [--slow-display] [--never-finish] [--play-seconds N]
string Arg(string name, string def) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : def; }
var server = new Uri(Arg("--server", "http://127.0.0.1:8920"));
var tokenFile = Arg("--token-file", Path.Combine(Environment.GetEnvironmentVariable("HOME") ?? ".", "secrets/class_tensei/cabinet_token"));
var token = File.ReadAllText(tokenFile).Trim();
var opt = new FakeCabinetOptions
{
    HashMismatch = args.Contains("--hash-mismatch"), SlowDisplay = args.Contains("--slow-display"), NeverFinishWave = args.Contains("--never-finish"),
    PlayTime = TimeSpan.FromSeconds(double.Parse(Arg("--play-seconds", "0"), System.Globalization.CultureInfo.InvariantCulture)),
};
var http = new HttpClient { BaseAddress = server };
http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
var wsUri = new UriBuilder(server) { Scheme = server.Scheme == "https" ? "wss" : "ws", Path = "/ws/cabinet" }.Uri;
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
while (!stop.IsCancellationRequested)
{
    await using var cab = new FakeCabinetClient(http, opt);
    try
    {
        await cab.ConnectAsync(ct => FakeCabinetClient.ConnectClientWebSocket(wsUri, token, ct), stop.Token);
        Console.WriteLine($"connected to {wsUri}");
        while (cab.IsOpen && !stop.IsCancellationRequested)
        {
            await Task.Delay(1000);
            while (cab.Received.TryDequeue(out var m)) Console.WriteLine($"<- {m["type"]}");
            while (cab.Errors.TryDequeue(out var e)) Console.WriteLine($"!! {e}");
        }
    }
    catch (Exception e) when (e is not OperationCanceledException) { Console.WriteLine($"connect failed: {e.Message}"); }
    try { await Task.Delay(5000, stop.Token); } catch (OperationCanceledException) { }
}
