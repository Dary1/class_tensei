using Tensei.Server.Ending;
using Tensei.Server.Infra;

namespace Tensei.Server;

public static partial class Features
{
    static partial void AddEnding(IServiceCollection s) => s.AddSingleton<EndingService>();

    static partial void MapEnding(WebApplication app) =>
        app.MapGet("/api/cabinet/ending", async (EndingService e, CancellationToken ct) =>
            Results.Text((await e.BuildAsync(ct)).ToJsonString(), "application/json")).RequireCabinet();
}
