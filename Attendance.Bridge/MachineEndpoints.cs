using System.Text;
using Microsoft.Extensions.Options;

namespace Attendance.Bridge;

/// <summary>
/// Where the attendance machine sends its punches and users on the office network (see <see cref="MachineProtocol"/>).
/// Everything is stored first (<see cref="LocalStore"/>) and sent to the website by <see cref="Forwarder"/>.
/// </summary>
public static class MachineEndpoints
{
    private const long MaxBodyBytes = 10 * 1024 * 1024;

    public static void MapMachine(this WebApplication app)
    {
        var group = app.MapGroup("/iclock");
        var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Machine");

        // Older firmware adds ".aspx" to the addresses.
        foreach (var cdata in new[] { "/cdata", "/cdata.aspx" })
        {
            group.MapGet(cdata, async (string? SN, string? pushver, LocalStore store, IOptions<BridgeOptions> options) =>
            {
                if (Refuse(SN, options.Value, log) is { } refused)
                    return refused;
                await ContactAsync(store, SN!);
                if (!string.IsNullOrWhiteSpace(pushver))
                    await store.SetAsync(StateKeys.MachinePushVersion, pushver);
                log.LogInformation("Machine {Serial} connected (push version {Version})", SN, pushver);
                return Text(MachineProtocol.Options(SN!));
            });

            group.MapPost(cdata, async (HttpContext context, string? SN, string? table, LocalStore store, MachineBlocking blocking, IOptions<BridgeOptions> options) =>
            {
                if (Refuse(SN, options.Value, log) is { } refused)
                    return refused;
                var body = await ReadBodyAsync(context);
                await ContactAsync(store, SN!);
                if (string.Equals(table, "ATTLOG", StringComparison.OrdinalIgnoreCase))
                {
                    var punches = MachineProtocol.ParseAttLog(body);
                    var added = await store.AddPunchesAsync(punches, DateTime.Now);
                    await blocking.AfterPunchesAsync(punches);
                    log.LogInformation("Machine {Serial}: {Count} punches ({New} new)", SN, punches.Count, added);
                    return Text($"OK: {punches.Count}");
                }
                // Users come in the operation log or the user table. Fingerprints, faces and photos are kept only
                // for someone who is being blocked (MachineBlocking), and only on this PC.
                var users = MachineProtocol.ParseUsers(body);
                if (users.Count > 0)
                    log.LogInformation("Machine {Serial}: {Count} users ({Changed} new or renamed)", SN, users.Count,
                        await store.UpsertUsersAsync(users, DateTime.Now));
                if (await blocking.ReceiveRecordsAsync(table, body, DateTime.Now) is > 0 and var kept)
                    log.LogInformation("Machine {Serial}: kept {Count} records of users being blocked", SN, kept);
                return Text($"OK: {CountLines(body)}");
            });
        }

        // Newer firmware answers "DATA QUERY" here, a table at a time.
        foreach (var querydata in new[] { "/querydata", "/querydata.aspx" })
        {
            group.MapPost(querydata, async (HttpContext context, string? SN, string? tablename, LocalStore store, MachineBlocking blocking, IOptions<BridgeOptions> options) =>
            {
                if (Refuse(SN, options.Value, log) is { } refused)
                    return refused;
                var body = await ReadBodyAsync(context);
                await ContactAsync(store, SN!);
                var users = MachineProtocol.ParseUsers(body);
                if (users.Count > 0)
                    await store.UpsertUsersAsync(users, DateTime.Now);
                var punches = MachineProtocol.ParseQueryPunches(body);
                if (punches.Count > 0)
                {
                    await store.AddPunchesAsync(punches, DateTime.Now);
                    await blocking.AfterPunchesAsync(punches);
                }
                if (await blocking.ReceiveRecordsAsync(tablename, body, DateTime.Now) is > 0 and var kept)
                    log.LogInformation("Machine {Serial}: kept {Count} records of users being blocked", SN, kept);
                log.LogInformation("Machine {Serial}: querydata {Table}: {Users} users, {Punches} punches", SN, tablename, users.Count, punches.Count);
                return Text($"{tablename ?? "user"}={CountLines(body)}");
            });
        }

        foreach (var getrequest in new[] { "/getrequest", "/getrequest.aspx" })
        {
            group.MapGet(getrequest, async (string? SN, string? INFO, LocalStore store, MachineBlocking blocking, IOptions<BridgeOptions> options) =>
            {
                if (Refuse(SN, options.Value, log) is { } refused)
                    return refused;
                await ContactAsync(store, SN!);
                // Many machines add "INFO=firmware,users,fingerprints,attendance records,IP,…" to this request.
                if (MachineProtocol.ParseInfoQuery(INFO) is { } counts)
                    await SaveCountsAsync(store, counts);
                await blocking.ContinueAsync(DateTime.Now);
                var command = await store.NextCommandAsync(DateTime.Now);
                if (command != "OK")
                    log.LogInformation("Machine {Serial}: given command {Command}", SN, Shown(command));
                return Text(command);
            });
        }

        foreach (var devicecmd in new[] { "/devicecmd", "/devicecmd.aspx" })
        {
            group.MapPost(devicecmd, async (HttpContext context, string? SN, LocalStore store, MachineBlocking blocking, IOptions<BridgeOptions> options) =>
            {
                if (Refuse(SN, options.Value, log) is { } refused)
                    return refused;
                var body = await ReadBodyAsync(context);
                log.LogInformation("Machine {Serial}: command answer {Answer}", SN, body.Trim());
                await store.CommandsDoneAsync(MachineProtocol.ParseCommandResults(body), DateTime.Now);
                await blocking.ContinueAsync(DateTime.Now);
                // The answer to INFO lists what the machine holds ("UserCount=21", "TransactionCount=5", …).
                if (MachineProtocol.ParseInfoAnswer(body) is { } counts)
                    await SaveCountsAsync(store, counts);
                return Text("OK");
            });
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> RefusedLogged = new();

    /// <summary>A machine without a serial number, or another machine than the one set in MachineSerial, is refused.</summary>
    private static IResult? Refuse(string? serial, BridgeOptions options, ILogger log)
    {
        if (string.IsNullOrWhiteSpace(serial) || serial.Length > 40)
            return Results.Text("Missing serial number (SN).", "text/plain", Encoding.UTF8, StatusCodes.Status400BadRequest);
        if (!string.IsNullOrWhiteSpace(options.MachineSerial) && !string.Equals(serial.Trim(), options.MachineSerial.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            // Said once a minute (the machine calls every few seconds), so a wrong MachineSerial is easy to spot.
            var now = DateTime.Now;
            if (!RefusedLogged.TryGetValue(serial, out var last) || now - last > TimeSpan.FromMinutes(1))
            {
                RefusedLogged[serial] = now;
                log.LogWarning("Refused machine {Serial}: MachineSerial in appsettings.json is {Expected}. Set it to \"{Serial}\" or to \"\" and restart.",
                    serial, options.MachineSerial, serial);
            }
            return Results.Text($"Machine {serial} is not the one set in MachineSerial.", "text/plain", Encoding.UTF8, StatusCodes.Status403Forbidden);
        }
        return null;
    }

    private static async Task SaveCountsAsync(LocalStore store, (int? Users, int? Records) counts)
    {
        if (counts.Users is int users)
            await store.SetAsync(StateKeys.MachineUsers, users.ToString());
        if (counts.Records is int records)
            await store.SetAsync(StateKeys.MachineRecords, records.ToString());
        await store.SetAsync(StateKeys.MachineInfoAt, LocalStore.Text(DateTime.Now));
    }

    private static async Task ContactAsync(LocalStore store, string serial)
    {
        await store.SetAsync(StateKeys.MachineSerial, serial.Trim());
        await store.SetAsync(StateKeys.MachineLastContact, LocalStore.Text(DateTime.Now));
    }

    private static async Task<string> ReadBodyAsync(HttpContext context)
    {
        if (context.Request.ContentLength > MaxBodyBytes)
            throw new BadHttpRequestException("Too much data in one post.", StatusCodes.Status413PayloadTooLarge);
        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
        return await reader.ReadToEndAsync(context.RequestAborted);
    }

    private static int CountLines(string body) => body.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;

    /// <summary>Commands as written to the log: shortened, so a fingerprint or a photo being put back is not written out.</summary>
    private static string Shown(string commands) =>
        string.Join(" | ", commands.Split('\n').Select(c => c.Length > 120 ? $"{c[..120]}… ({c.Length} characters)" : c));

    /// <summary>Plain text for the machine. A name in another script (put back with a blocked user) goes as UTF-8, as the machine sent it.</summary>
    private static IResult Text(string text) => Results.Text(text, "text/plain", text.All(char.IsAscii) ? Encoding.ASCII : Encoding.UTF8);
}
