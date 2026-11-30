namespace Tensei.Server;

/// <summary>Registration hook for feature modules (voting, test environment, ending — REQ-0007).</summary>
public static partial class Features
{
    public static void AddFeatureServices(IServiceCollection s) { AddVoting(s); }
    public static void MapFeatureEndpoints(WebApplication app) { MapVoting(app); }

    static partial void AddVoting(IServiceCollection s);
    static partial void MapVoting(WebApplication app);
}
