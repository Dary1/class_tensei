namespace Tensei.Server.Engine;

/// <summary>Selects the wave engine: `Tensei:Engine` = `core` (Tensei.Core, default once available) or `stub`.</summary>
public static class EngineFactory
{
    public static IWaveEngine Create(IServiceProvider sp, IConfiguration cfg)
    {
        var kind = cfg["Tensei:Engine"] ?? "core";
        return kind switch
        {
            "core" => sp.GetRequiredService<CoreWaveEngine>(),
            _ => sp.GetRequiredService<StubWaveEngine>(),
        };
    }
}
