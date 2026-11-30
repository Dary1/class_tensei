using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Tensei.Server;
using Tensei.Server.Cabinet;
using Tensei.Server.Data;
using Tensei.Server.Engine;
using Tensei.Server.Game;
using Tensei.Server.Infra;
using Tensei.Server.Services;

if (args.Length > 0 && Cli.IsCommand(args[0])) return await Cli.RunAsync(args);
var app = TenseiApp.Build(args);
await app.RunAsync();
return 0;

public partial class Program;

namespace Tensei.Server
{
    public static class TenseiApp
    {
        public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
        {
            var b = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ApplicationName = typeof(TenseiApp).Assembly.GetName().Name });
            b.Configuration.AddEnvironmentVariables();
            configure?.Invoke(b);
            AddServices(b.Services, b.Configuration);
            var app = b.Build();
            Configure(app);
            return app;
        }

        public static void AddServices(IServiceCollection s, IConfiguration cfg)
        {
            var opt = new TenseiOptions();
            cfg.GetSection("Tensei").Bind(opt);
            s.AddSingleton(opt);
            s.AddSingleton<SystemClock>();
            s.AddSingleton(sp => new SwitchableClock(sp.GetRequiredService<SystemClock>()));
            s.AddSingleton<IClock>(sp => sp.GetRequiredService<SwitchableClock>());
            s.AddSingleton<Db>();
            s.AddSingleton<LoginCodes>();
            s.AddSingleton<LoginThrottle>();
            s.AddSingleton<CodeSlips>();
            s.AddSingleton<AuditService>();
            s.AddSingleton<SettingsService>();
            s.AddSingleton<ContentStore>();
            s.AddSingleton<RulesProvider>();
            s.AddSingleton<Catalog>();
            s.AddSingleton<IngestService>();
            s.AddSingleton<StageProvider>();
            s.AddSingleton<StudentService>();
            s.AddSingleton<TeacherService>();
            s.AddSingleton<LockState>();
            s.AddSingleton<ShopService>();
            s.AddSingleton<GameService>();
            s.AddSingleton<RecordsService>();
            s.AddSingleton<AnnouncementService>();
            s.AddSingleton<CabinetHub>();
            s.AddSingleton<CabinetFeed>();
            s.AddSingleton<Tensei.Server.Avatars.AvatarStore>();
            s.AddSingleton<Tensei.Server.Prism.PrismUnitStore>();
            s.AddSingleton<Tensei.Server.Prism.PrismService>();
            s.AddHostedService(sp => sp.GetRequiredService<Tensei.Server.Prism.PrismService>());
            s.AddSingleton<BundleBuilder>();
            s.AddSingleton<Alerts>();
            s.AddSingleton<DayRunner>();
            s.AddSingleton<AdminActions>();
            s.AddHostedService<SchedulerService>();
            s.AddSingleton<StubWaveEngine>();
            s.AddSingleton<CoreWaveEngine>();
            s.AddSingleton<IWaveEngine>(sp => EngineFactory.Create(sp, cfg));
            s.AddHttpClient(VisionClient.HttpClientName, (sp, h) =>
            {
                h.BaseAddress = new Uri(sp.GetRequiredService<TenseiOptions>().VisionUrl);
                h.Timeout = TimeSpan.FromSeconds(45);
            });
            s.AddSingleton(sp => new VisionClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(VisionClient.HttpClientName)));
            Features.AddFeatureServices(s);

            s.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(opt.StatePath, "keys", "dp"))).SetApplicationName("tensei-server");
            s.AddScoped<StudentCookieEvents>();
            s.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o =>
            {
                o.Cookie.Name = "tensei_auth";
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = SameSiteMode.Lax;
                o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                o.ExpireTimeSpan = TimeSpan.FromDays(30);
                o.SlidingExpiration = true;
                o.LoginPath = "/login";
                o.EventsType = typeof(StudentCookieEvents);
            });
            s.AddAuthorization(o =>
            {
                o.AddPolicy(Roles.Student, p => p.RequireRole(Roles.Student));
                o.AddPolicy(Roles.Teacher, p => p.RequireRole(Roles.Teacher));
            });
            // Japanese text is emitted as UTF-8, not as numeric entities.
            s.AddWebEncoders(o => o.TextEncoderSettings = new System.Text.Encodings.Web.TextEncoderSettings(System.Text.Unicode.UnicodeRanges.All));
            s.AddAntiforgery(o =>
            {
                o.Cookie.Name = "tensei_af";
                o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                o.HeaderName = "RequestVerificationToken";
            });
            s.AddRazorPages(o =>
            {
                o.Conventions.AuthorizeFolder("/Student", Roles.Student);
                o.Conventions.AuthorizeFolder("/Admin", Roles.Teacher);
                o.Conventions.AllowAnonymousToPage("/Admin/Login");
            });
            s.Configure<ForwardedHeadersOptions>(o =>
            {
                o.ForwardedHeaders = ForwardedHeaders.XForwardedProto;
                o.KnownProxies.Clear();
                o.KnownProxies.Add(System.Net.IPAddress.Loopback);
                o.KnownProxies.Add(System.Net.IPAddress.IPv6Loopback);
            });
        }

        public static void Configure(WebApplication app)
        {
            app.Services.GetRequiredService<Db>().Migrate();
            app.UseForwardedHeaders();
            app.Use(async (ctx, next) =>
            {
                var h = ctx.Response.Headers;
                h["X-Content-Type-Options"] = "nosniff";
                h["X-Frame-Options"] = "DENY";
                h["Referrer-Policy"] = "same-origin";
                h["Content-Security-Policy"] = "default-src 'self'; img-src 'self' data:; style-src 'self'; script-src 'self'; connect-src 'self'; frame-ancestors 'none'; form-action 'self'";
                h["X-Robots-Tag"] = "noindex";
                await next();
            });
            app.UseExceptionHandler("/Error");
            app.UseStaticFiles();
            app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapRazorPages();
            Endpoints.Map(app);
        }
    }
}
