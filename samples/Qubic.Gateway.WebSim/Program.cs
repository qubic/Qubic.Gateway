using Qubic.Gateway.WebSim;
using Qubic.Gateway.WebSim.Components;

// Container HEALTHCHECK mode: `qubic-gateway-websim --healthcheck` probes "/".
if (args.Length > 0 && args[0] == "--healthcheck")
{
    try
    {
        var url = (Environment.GetEnvironmentVariable("ASPNETCORE_URLS") ?? "http://127.0.0.1:8080")
            .Split(';')[0].Replace("+", "127.0.0.1").Replace("0.0.0.0", "127.0.0.1").TrimEnd('/');
        using var hc = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        return (int)(await hc.GetAsync(url + "/")).StatusCode == 200 ? 0 : 1;
    }
    catch { return 1; }
}

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddSingleton<SimState>();

var app = builder.Build();
app.MapStaticAssets();   // .NET 9/10: serves _framework/blazor.web.js + wwwroot assets (UseStaticFiles does not, when published)
app.UseAntiforgery();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

// Start the engine (tick polling, deposit monitor) when the app boots.
app.Services.GetRequiredService<SimState>().Start();

app.Run();
return 0;
