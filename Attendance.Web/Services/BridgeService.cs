using System.Globalization;
using System.Text.Json;
using Attendance.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace Attendance.Web.Services;

// ---------- What the Attendance Bridge sends (JSON, header X-Api-Key) ----------

/// <summary>POST /api/bridge/users: users enrolled on the machine (all, or the ones that changed).</summary>
public sealed record BridgeUsers(List<BridgeUser> Users);

/// <param name="Pin">The user's number on the machine (12 → staff ID M00012).</param>
public sealed record BridgeUser(string Pin, string? Name);

/// <summary>POST /api/bridge/punches: punches from the machine (new ones, or older ones after a request).</summary>
public sealed record BridgePunches(List<BridgePunch> Punches);

public sealed record BridgePunch(string Pin, DateTime Time);

/// <summary>POST /api/bridge/status, every 30 seconds: how the bridge and the machine are doing.</summary>
public sealed record BridgeStatus(string? Version, string? MachineSerial, DateTime? MachineLastContact, int PunchesWaiting,
    string? LastError);

/// <summary>The answer to a status post: what the super admin asked the machine for, if anything.</summary>
public sealed record BridgeRequests(bool GetUsers, DateTime? PunchesFrom, DateTime? PunchesTo);

public sealed record UsersResult(int Added, int Renamed);

public sealed record PunchesResult(int Received, int Added, int AlreadyHad, int NewUsers, int DaysUpdated);

/// <summary>The last status the bridge sent, and when (shown on Settings and the dashboard).</summary>
public sealed record BridgeState(DateTime At, string? FromAddress, BridgeStatus Status);

/// <summary>What the super admin asked for on Settings, waiting for the bridge's next status post.</summary>
public sealed record PendingRequests(bool GetUsers, DateTime? PunchesFrom, DateTime? PunchesTo, DateTime AskedAt);

public sealed class BridgeException(string message) : Exception(message);

/// <summary>
/// Receives what the Attendance Bridge (a Windows service on an office PC, next to the machine) sends: users and
/// punches. Punches are stored as they are; each affected day's visits are then worked out again from all
/// of that day's punches (<see cref="VisitRules"/>), so late, repeated or out-of-order punches end up right.
/// </summary>
public class BridgeService(IDbContextFactory<AttendanceDbContext> dbFactory, SettingsService settings)
{
    public const int MaxUsers = 10_000;
    public const int MaxPunches = 50_000;
    public const int KeepLogs = 100;
    public const int MaxRequestDays = 366;

    private const string StateKey = "BridgeState";
    private const string RequestsKey = "BridgeRequests";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<UsersResult> ReceiveUsersAsync(BridgeUsers request, string? fromAddress)
    {
        try
        {
            if (request.Users is null || request.Users.Count > MaxUsers)
                throw new BridgeException($"Send a list of at most {MaxUsers} users.");
            await using var db = await dbFactory.CreateDbContextAsync();
            var now = settings.Now;
            var users = await db.Users.Where(u => u.Role == Roles.Staff).ToDictionaryAsync(u => u.Login);
            int added = 0, renamed = 0;
            foreach (var item in request.Users)
            {
                if (StaffCode(item.Pin) is not { } code)
                    continue;
                var name = CleanName(item.Name, code);
                if (users.TryGetValue(code, out var user))
                {
                    // A name typed on the machine replaces the "User M00012" made from a punch, or an old name.
                    if (!string.IsNullOrWhiteSpace(item.Name) && user.Name != name)
                    {
                        user.Name = name;
                        user.NameKey = AccountService.NormalizeName(name);
                        user.UpdatedAt = now;
                        renamed++;
                    }
                    continue;
                }
                users[code] = NewStaff(db, code, item.Pin.Trim(), name, now);
                added++;
            }
            await db.SaveChangesAsync();
            await LogAsync(fromAddress, true, $"{request.Users.Count} users from the machine → {added} new, {renamed} renamed");
            return new UsersResult(added, renamed);
        }
        catch (BridgeException ex)
        {
            await LogAsync(fromAddress, false, ex.Message);
            throw;
        }
    }

    public async Task<PunchesResult> ReceivePunchesAsync(BridgePunches request, string? fromAddress)
    {
        try
        {
            var result = await ReceivePunchesCoreAsync(request);
            if (result.Received > 0)
            {
                var days = request.Punches.Select(p => p.Time.Date).Distinct().Order().ToList();
                await LogAsync(fromAddress, true,
                    $"{result.Received} punches ({days[0]:dd-MMM}{(days.Count > 1 ? $" – {days[^1]:dd-MMM-yyyy}" : $"-{days[0]:yyyy}")}) → " +
                    $"{result.Added} new, {result.AlreadyHad} already here" + (result.NewUsers > 0 ? $", {result.NewUsers} new users" : ""));
            }
            return result;
        }
        catch (BridgeException ex)
        {
            await LogAsync(fromAddress, false, ex.Message);
            throw;
        }
    }

    private async Task<PunchesResult> ReceivePunchesCoreAsync(BridgePunches request)
    {
        if (request.Punches is null || request.Punches.Count > MaxPunches)
            throw new BridgeException($"Send a list of at most {MaxPunches} punches.");
        var now = settings.Now;
        var latest = now.AddDays(2); // a machine clock a little ahead is fine; years ahead is a wrong clock
        var valid = request.Punches
            .Select(p => (Code: StaffCode(p.Pin), p.Pin, Time: TruncateToSeconds(p.Time)))
            .Where(p => p.Code is not null && p.Time.Year >= 2000 && p.Time <= latest)
            .Distinct()
            .ToList();

        await using var db = await dbFactory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var users = await db.Users.Where(u => u.Role == Roles.Staff).ToDictionaryAsync(u => u.Login);
        var newUsers = 0;
        foreach (var (code, pin, _) in valid.DistinctBy(p => p.Code))
            if (!users.ContainsKey(code!))
            {
                // Punched before the users were sent: made now, named when the machine's user list arrives.
                users[code!] = NewStaff(db, code!, pin.Trim(), $"User {code}", now);
                newUsers++;
            }
        await db.SaveChangesAsync();

        var added = 0;
        var touched = new HashSet<(int UserId, DateTime Day)>();
        foreach (var group in valid.GroupBy(p => users[p.Code!].Id))
        {
            var times = group.Select(p => p.Time).ToList();
            var from = times.Min();
            var to = times.Max();
            var existing = (await db.Punches.Where(p => p.UserId == group.Key && p.Time >= from && p.Time <= to)
                .Select(p => p.Time).ToListAsync()).ToHashSet();
            foreach (var time in times.Where(t => !existing.Contains(t)))
            {
                db.Punches.Add(new Punch { UserId = group.Key, Time = time, ReceivedAt = now });
                touched.Add((group.Key, time.Date));
                added++;
            }
        }
        await db.SaveChangesAsync();

        foreach (var (userId, day) in touched)
            await RebuildDayAsync(db, userId, day);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return new PunchesResult(request.Punches.Count, added, valid.Count - added, newUsers, touched.Count);
    }

    /// <summary>Makes a user's visits of one day again from all of that day's punches.</summary>
    private static async Task RebuildDayAsync(AttendanceDbContext db, int userId, DateTime day)
    {
        var next = day.AddDays(1);
        var punches = await db.Punches.Where(p => p.UserId == userId && p.Time >= day && p.Time < next).Select(p => p.Time).ToListAsync();
        await db.Visits.Where(v => v.UserId == userId && v.CheckIn >= day && v.CheckIn < next).ExecuteDeleteAsync();
        foreach (var (checkIn, checkOut) in VisitRules.Pair(punches))
            db.Visits.Add(new Visit { UserId = userId, CheckIn = checkIn, CheckOut = checkOut });
    }

    // ---------- Status and requests ----------

    /// <summary>Keeps the bridge's status and hands over what the super admin asked for (once).</summary>
    public async Task<BridgeRequests> StatusAsync(BridgeStatus status, string? fromAddress)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        // The bridge sends the machine's last contact in UTC (its PC clock may be in another zone): shown in office time.
        if (status.MachineLastContact is { Kind: DateTimeKind.Utc } utc)
            status = status with { MachineLastContact = settings.ToOfficeTime(utc) };
        await WriteAsync(db, StateKey, new BridgeState(settings.Now, fromAddress, status));
        var pending = await ReadAsync<PendingRequests>(db, RequestsKey);
        if (pending is not null)
            db.Settings.Remove((await db.Settings.FindAsync(RequestsKey))!);
        await db.SaveChangesAsync();
        return pending is null ? new BridgeRequests(false, null, null) : new BridgeRequests(pending.GetUsers, pending.PunchesFrom, pending.PunchesTo);
    }

    public async Task<BridgeState?> GetStateAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await ReadAsync<BridgeState>(db, StateKey);
    }

    public async Task<PendingRequests?> GetPendingAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await ReadAsync<PendingRequests>(db, RequestsKey);
    }

    /// <summary>Asks the machine (through the bridge, at its next status post) for its users and/or older punches.</summary>
    public async Task<string?> RequestAsync(bool getUsers, DateTime? punchesFrom, DateTime? punchesTo)
    {
        if (punchesFrom is DateTime from && punchesTo is DateTime to)
        {
            if (to.Date < from.Date)
                return "The From date must be before the To date.";
            if ((to.Date - from.Date).TotalDays >= MaxRequestDays)
                return $"Ask for at most {MaxRequestDays} days.";
            if (to.Date > settings.Today)
                return "The To date cannot be after today.";
        }
        else if (!getUsers)
            return "Nothing to ask for.";
        await using var db = await dbFactory.CreateDbContextAsync();
        var pending = await ReadAsync<PendingRequests>(db, RequestsKey);
        await WriteAsync(db, RequestsKey, new PendingRequests(
            getUsers || pending?.GetUsers == true,
            punchesFrom?.Date ?? pending?.PunchesFrom,
            punchesTo?.Date ?? pending?.PunchesTo,
            settings.Now));
        await db.SaveChangesAsync();
        return null;
    }

    public async Task<List<SyncLog>> GetLogAsync(int take = 20)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.SyncLogs.AsNoTracking().OrderByDescending(l => l.Id).Take(take).ToListAsync();
    }

    // ---------- Helpers ----------

    /// <summary>Staff ID from the machine's user number: 12 → M00012; other IDs (letters) as typed, in capitals.</summary>
    public static string? StaffCode(string? pin)
    {
        pin = pin?.Trim();
        if (string.IsNullOrEmpty(pin) || pin.Length > 20)
            return null;
        if (long.TryParse(pin, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            return number is > 0 and <= 99_999 ? $"M{number:00000}" : number > 99_999 ? $"M{number}" : null;
        var code = pin.ToUpperInvariant();
        return code == DatabaseSetup.SuperAdminLogin ? null : code;
    }

    private static AppUser NewStaff(AttendanceDbContext db, string code, string pin, string name, DateTime now)
    {
        var user = new AppUser
        {
            Login = code, Pin = pin, Name = name, NameKey = AccountService.NormalizeName(name), Role = Roles.Staff,
            CreatedAt = now, UpdatedAt = now
        };
        AccountService.SetFirstPassword(user);
        db.Users.Add(user);
        return user;
    }

    private static string CleanName(string? name, string code)
    {
        name = name?.Trim();
        return string.IsNullOrEmpty(name) ? $"User {code}" : name.Length > 100 ? name[..100] : name;
    }

    private static DateTime TruncateToSeconds(DateTime time) => new(time.Ticks - time.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Unspecified);

    private async Task LogAsync(string? fromAddress, bool success, string text)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        db.SyncLogs.Add(new SyncLog
        {
            At = settings.Now, FromAddress = fromAddress is { Length: > 60 } a ? a[..60] : fromAddress, Success = success,
            Text = text.Length > 1000 ? text[..1000] : text
        });
        await db.SaveChangesAsync();
        var old = await db.SyncLogs.OrderByDescending(l => l.Id).Skip(KeepLogs).Select(l => l.Id).ToListAsync();
        if (old.Count > 0)
            await db.SyncLogs.Where(l => old.Contains(l.Id)).ExecuteDeleteAsync();
    }

    private static async Task<T?> ReadAsync<T>(AttendanceDbContext db, string key) where T : class
    {
        var json = await db.Settings.AsNoTracking().Where(s => s.Key == key).Select(s => s.Value).FirstOrDefaultAsync();
        try
        {
            return string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<T>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task WriteAsync<T>(AttendanceDbContext db, string key, T value)
    {
        var json = JsonSerializer.Serialize(value, Json);
        var row = await db.Settings.FindAsync(key);
        if (row is null)
            db.Settings.Add(new Setting { Key = key, Value = json });
        else
            row.Value = json;
    }
}

/// <summary>Whether the bridge and the machine are reporting in; a problem to show the super admin, or null.</summary>
public static class BridgeHealth
{
    /// <summary>The bridge reports every 30 seconds; this long without a report means it is off or offline.</summary>
    public static readonly TimeSpan BridgeQuiet = TimeSpan.FromMinutes(5);

    /// <summary>The machine asks the bridge for commands every few seconds; this long without means it lost contact.</summary>
    public static readonly TimeSpan MachineQuiet = TimeSpan.FromMinutes(10);

    public static string? Problem(BridgeState? state, DateTime now) => state switch
    {
        null => "The Attendance Bridge has not connected yet. Make a key below, then install the bridge on an office PC.",
        { At: var at } when now - at > BridgeQuiet =>
            $"The Attendance Bridge last reported at {at:dd-MMM h:mm tt}. Is the office PC on and online?",
        { Status.MachineLastContact: null } =>
            "The bridge is running, but the attendance machine has not contacted it yet. Check the machine's Cloud Server setting.",
        { Status.MachineLastContact: DateTime seen } when state.At - seen > MachineQuiet =>
            $"The attendance machine last contacted the bridge at {seen:dd-MMM h:mm tt}. Is the machine on and on the network?",
        { Status.LastError: { Length: > 0 } error } => "The bridge reports: " + error,
        _ => null
    };
}

/// <summary>
/// How a day's punches become visits: they alternate in, out, in, out… as often as the person comes and goes.
/// <list type="bullet">
/// <item>A punch within <see cref="MinStay"/> of checking in is the same press repeated (ignored).</item>
/// <item>A punch within <see cref="DoublePress"/> after checking out is ignored too.</item>
/// <item>A last check-in with no later punch that day stays open ("no check-out").</item>
/// </list>
/// </summary>
public static class VisitRules
{
    public static readonly TimeSpan MinStay = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan DoublePress = TimeSpan.FromMinutes(2);

    public static List<(DateTime In, DateTime? Out)> Pair(IEnumerable<DateTime> punches)
    {
        var visits = new List<(DateTime In, DateTime? Out)>();
        DateTime? open = null;
        DateTime? lastOut = null;
        foreach (var time in punches.Distinct().Order())
        {
            if (open is DateTime checkIn)
            {
                if (time - checkIn < MinStay)
                    continue;
                visits.Add((checkIn, time));
                open = null;
                lastOut = time;
            }
            else if (lastOut is DateTime left && time - left < DoublePress)
                continue;
            else
                open = time;
        }
        if (open is DateTime stillIn)
            visits.Add((stillIn, null));
        return visits;
    }
}
