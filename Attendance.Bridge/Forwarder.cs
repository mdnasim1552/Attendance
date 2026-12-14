using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Attendance.Bridge;

/// <summary>
/// What the website asked the machine for (answer to a status report). <paramref name="Blocked"/> is everyone who
/// should be blocked on the machine now (their machine numbers; null from an older website: nothing changes), and
/// <paramref name="BlocksRetry"/> changes when the super admin presses "Try again" (see <see cref="MachineBlocking"/>).
/// </summary>
public sealed record WebsiteRequests(bool GetUsers, DateTime? PunchesFrom, DateTime? PunchesTo, List<string>? Blocked = null, long? BlocksRetry = null);

/// <summary>
/// Sends what the machine gave to the Attendance website, over https with the key:
/// <list type="bullet">
/// <item>every <see cref="BridgeOptions.SendEverySeconds"/>: new users (POST /api/bridge/users), then new punches
/// (POST /api/bridge/punches, <see cref="BatchSize"/> at a time). A punch is marked sent only when the website said OK,
/// so when the internet is down they wait on this PC and go later;</item>
/// <item>every <see cref="BridgeOptions.StatusEverySeconds"/>: a status report (POST /api/bridge/status). Its answer
/// carries "Ask the machine" requests from the website's Settings, which become commands for the machine, and who
/// should be blocked on the machine. While someone is being blocked or put back, the report goes with every send,
/// so the website's People page follows along.</item>
/// </list>
/// </summary>
public sealed class Forwarder(LocalStore store, MachineBlocking blocking, IOptions<BridgeOptions> options, IHttpClientFactory httpFactory, ILogger<Forwarder> logger)
    : BackgroundService
{
    public const string ClientName = "website";
    public const int BatchSize = 2000;
    public static readonly string Version = typeof(Forwarder).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private string? _lastLogged;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        var nextStatus = DateTime.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            var http = httpFactory.CreateClient(ClientName);
            try
            {
                if (settings.Problem() is { } problem)
                    throw new BridgeSendException(problem);
                await SendAsync(store, settings, http, DateTime.Now, stoppingToken);
                if (DateTime.Now >= nextStatus || blocking.HasNews)
                {
                    await ReportAsync(store, blocking, settings, http, DateTime.Now, stoppingToken);
                    nextStatus = DateTime.Now.AddSeconds(settings.StatusEverySeconds);
                }
                await store.SetAsync(StateKeys.LastError, null);
                Log(null);
            }
            catch (Exception ex) when (ex is BridgeSendException or HttpRequestException or TaskCanceledException && !stoppingToken.IsCancellationRequested)
            {
                var message = ex is TaskCanceledException ? "The website did not answer in time (no internet?)." : ex.Message;
                await store.SetAsync(StateKeys.LastError, message);
                Log(message);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(2, settings.SendEverySeconds)), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>Sends the users and punches not sent yet. Returns how many punches went.</summary>
    public static async Task<int> SendAsync(LocalStore store, BridgeOptions settings, HttpClient http, DateTime now, CancellationToken cancel = default)
    {
        var users = await store.GetUnsentUsersAsync();
        if (users.Count > 0)
        {
            await PostAsync(http, settings, "/api/bridge/users", new { users = users.Select(u => new { pin = u.Pin, name = u.Name }) }, cancel);
            await store.MarkUsersSentAsync(users);
        }

        var sent = 0;
        while (true)
        {
            var punches = await store.GetUnsentPunchesAsync(BatchSize);
            if (punches.Count == 0)
                break;
            await PostAsync(http, settings, "/api/bridge/punches",
                new { punches = punches.Select(p => new { pin = p.Pin, time = p.Time.ToString("yyyy-MM-ddTHH:mm:ss") }) }, cancel);
            await store.MarkPunchesSentAsync(punches.Select(p => p.Id).ToList(), now);
            await store.SetAsync(StateKeys.LastSentAt, LocalStore.Text(now));
            sent += punches.Count;
            if (punches.Count < BatchSize)
                break;
        }
        return sent;
    }

    /// <summary>Reports how things are, and turns the website's requests into commands for the machine.</summary>
    public static async Task<WebsiteRequests> ReportAsync(LocalStore store, MachineBlocking blocking, BridgeOptions settings, HttpClient http, DateTime now,
        CancellationToken cancel = default)
    {
        var lastContact = await store.GetAsync(StateKeys.MachineLastContact);
        var status = new
        {
            version = Version,
            machineSerial = await store.GetAsync(StateKeys.MachineSerial),
            // In UTC: this PC's clock may be set to another time zone than the office; the website converts it.
            machineLastContact = lastContact is null ? (string?)null : LocalStore.ParseTime(lastContact).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ"),
            punchesWaiting = await store.CountUnsentPunchesAsync(),
            lastError = await store.GetAsync(StateKeys.LastError),
            // Who is blocked on the machine, or on the way there or back. Never their fingerprints.
            blocks = (await blocking.ReportAsync()).Select(b => new { pin = b.Pin, state = b.State, saved = b.Saved, error = b.Error })
        };
        using var response = await PostAsync(http, settings, "/api/bridge/status", status, cancel);
        var requests = await response.Content.ReadFromJsonAsync<WebsiteRequests>(Json, cancel) ?? new WebsiteRequests(false, null, null);
        await blocking.ApplyAsync(requests.Blocked, requests.BlocksRetry, now);
        if (requests.GetUsers)
        {
            await store.ResendAllUsersAsync();
            await store.QueueCommandAsync(MachineProtocol.GetUsersCommand, now);
        }
        if (requests.PunchesFrom is DateTime from && requests.PunchesTo is DateTime to)
            await store.QueueCommandAsync(MachineProtocol.GetPunchesCommand(from, to), now);
        return requests;
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient http, BridgeOptions settings, string path, object body, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, settings.ServerUrl!.Trim().TrimEnd('/') + path)
        {
            Content = JsonContent.Create(body, options: Json)
        };
        request.Headers.Add("X-Api-Key", settings.ApiKey!.Trim());
        var response = await http.SendAsync(request, cancel);
        if (response.IsSuccessStatusCode)
            return response;
        var text = await response.Content.ReadAsStringAsync(cancel);
        response.Dispose();
        throw new BridgeSendException(response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "The website refused the key: copy it again from the website's Settings into appsettings.json.",
            HttpStatusCode.NotFound => "No Attendance website at ServerUrl (404): check the address.",
            HttpStatusCode.TooManyRequests => "The website is refusing this PC for a while after wrong keys. Fix the key and wait 15 minutes.",
            _ => $"The website answered {(int)response.StatusCode}: {ErrorText(text)}"
        });
    }

    private static string ErrorText(string text)
    {
        try
        {
            if (JsonSerializer.Deserialize<JsonElement>(text).TryGetProperty("error", out var error))
                return error.GetString() ?? "";
        }
        catch (JsonException)
        {
        }
        return text.Length > 200 ? text[..200] + "…" : text;
    }

    /// <summary>Problems are logged once each (not every 10 seconds), and when they end.</summary>
    private void Log(string? problem)
    {
        if (problem == _lastLogged)
            return;
        if (problem is null)
            logger.LogInformation("Sending to the website works again.");
        else
            logger.LogWarning("Cannot send to the website: {Problem}", problem);
        _lastLogged = problem;
    }
}

public sealed class BridgeSendException(string message) : Exception(message);
