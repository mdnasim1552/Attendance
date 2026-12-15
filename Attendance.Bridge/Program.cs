using Attendance.Bridge;
using Microsoft.Extensions.Options;

// Attendance Bridge: a Windows service on an office PC. The attendance machine sends its punches here over the office
// network; they are kept in App_Data\bridge.db and sent to the Attendance website (see Forwarder).
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    // As a service the working folder is C:\Windows\System32: settings and data are next to the program instead.
    ContentRootPath = AppContext.BaseDirectory
});
// This PC's own values (ServerUrl, ApiKey…): appsettings.Local.json next to the program, never committed.
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);
builder.Host.UseWindowsService(o => o.ServiceName = "Attendance Bridge");

builder.Services.Configure<BridgeOptions>(builder.Configuration.GetSection("Bridge"));
var port = builder.Configuration.GetValue("Bridge:Port", 8085);

var dataDirectory = Path.Combine(AppContext.BaseDirectory, "App_Data");
Directory.CreateDirectory(dataDirectory);

// The machine may send with plain http or with HTTPS (its Cloud Server Setting): both are answered on the same port.
builder.WebHost.ConfigureKestrel(kestrel =>
{
    var log = kestrel.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger("Machine");
    var certificate = BridgeCertificate.LoadOrCreate(dataDirectory, log);
    kestrel.ListenAnyIP(port, listen => listen.UseHttpOrHttps(certificate, log));
});
builder.Services.AddSingleton(new LocalStore(Path.Combine(dataDirectory, "bridge.db")));
builder.Services.AddSingleton<MachineBlocking>();
builder.Services.AddHttpClient(Forwarder.ClientName, c => c.Timeout = TimeSpan.FromSeconds(60));
builder.Services.AddHostedService<Forwarder>();

var app = builder.Build();

app.MapMachine();

// Ask the machine, at its next visit, how many users and attendance records it holds (shown on the page below).
await app.Services.GetRequiredService<LocalStore>().QueueCommandAsync(MachineProtocol.InfoCommand, DateTime.Now);

app.Logger.LogInformation("Waiting for the attendance machine on port {Port} (http or HTTPS)", port);
if (app.Services.GetRequiredService<IOptions<BridgeOptions>>().Value.Warning() is { } unsafeSetting)
    app.Logger.LogWarning("{Warning}", unsafeSetting);

// A small status page for the office network: http(s)://this-pc:port/
app.MapGet("/", async (LocalStore store, IOptions<BridgeOptions> options) =>
{
    string Value(string? v) => System.Net.WebUtility.HtmlEncode(v ?? "—");
    var problem = options.Value.Problem() ?? await store.GetAsync(StateKeys.LastError);
    var warning = options.Value.Warning();
    var blocks = (await store.GetBlocksAsync()).Values.Where(b => b.Status != MachineBlock.Restored).ToList();
    var html = $"""
        <!DOCTYPE html><html><head><meta charset="utf-8"><title>Attendance Bridge</title>
        <style>body{"{"}font-family:Segoe UI,Arial;margin:2rem;color:#1f2937{"}"} td{"{"}padding:.3rem 1rem .3rem 0{"}"} .bad{"{"}color:#b91c1c{"}"} .ok{"{"}color:#047857{"}"} .warn{"{"}color:#b45309{"}"}</style></head>
        <body><h2>Attendance Bridge {Forwarder.Version}</h2>
        <p class="{(problem is null ? "ok" : "bad")}">{(problem is null ? "Working." : Value(problem))}</p>
        {(warning is null ? "" : $"<p class=\"warn\">{Value(warning)}</p>")}
        <table>
        <tr><td>Website</td><td>{Value(options.Value.ServerUrl)}</td></tr>
        <tr><td>Machine serial number</td><td>{Value(await store.GetAsync(StateKeys.MachineSerial))}</td></tr>
        <tr><td>Machine last contact</td><td>{Value(await store.GetAsync(StateKeys.MachineLastContact))}</td></tr>
        <tr><td>Users on the machine</td><td>{Value(await store.GetAsync(StateKeys.MachineUsers))}</td></tr>
        <tr><td>Attendance records on the machine</td><td>{Value(await store.GetAsync(StateKeys.MachineRecords))} <small>(counted {Value(await store.GetAsync(StateKeys.MachineInfoAt))})</small></td></tr>
        <tr><td>Punches waiting to send</td><td>{await store.CountUnsentPunchesAsync()}</td></tr>
        <tr><td>Last sent to the website</td><td>{Value(await store.GetAsync(StateKeys.LastSentAt))}</td></tr>
        <tr><td>Commands waiting for the machine</td><td>{await store.CountWaitingCommandsAsync()}</td></tr>
        <tr><td>Blocked on the machine</td><td>{blocks.Count(b => b.Status == MachineBlock.Blocked)} <small>({blocks.Count(b => b.Status != MachineBlock.Blocked)} being blocked, put back or failed)</small></td></tr>
        </table></body></html>
        """;
    return Results.Content(html, "text/html");
});

app.Run();
