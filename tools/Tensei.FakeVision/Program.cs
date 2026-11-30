using Tensei.FakeVision;

// Standalone fake vision service: dotnet Tensei.FakeVision.dll [--urls http://127.0.0.1:8932]
var b = WebApplication.CreateBuilder(args);
if (string.IsNullOrEmpty(b.Configuration["urls"])) b.WebHost.UseUrls("http://127.0.0.1:8932");
var app = b.Build();
FakeVisionApp.Map(app, new FakeVisionState());
app.Run();

