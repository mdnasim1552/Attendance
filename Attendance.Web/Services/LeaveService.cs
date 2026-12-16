using System.Globalization;
using Attendance.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace Attendance.Web.Services;

/// <summary>A person's leave of one kind over days in a row.</summary>
public sealed record LeaveRun(int UserId, DateTime From, DateTime To, string Type, int Part = LeavePart.Whole)
{
    public double Days => Part == LeavePart.Whole ? (To - From).Days + 1 : 0.5;
    public string Kind => Type + LeavePart.Suffix(Part);
}

/// <summary>
/// Which part of a day is leave. With half a day the person works the other half: late and early are judged against
/// that half, and without a visit the day is absent.
/// </summary>
public static class LeavePart
{
    public const int Whole = 0, First = 1, Second = 2;

    public static string Text(int part) => part switch { First => "First half", Second => "Second half", _ => "Whole day" };

    /// <summary>"" or " · first half".</summary>
    public static string Suffix(int part) => part == Whole ? "" : " · " + Text(part).ToLowerInvariant();

    /// <summary>"0.5 day", "1 day", "3 days".</summary>
    public static string DaysText(double days) => $"{days} {(days <= 1 ? "day" : "days")}";

    /// <summary>The hours the person still works on a day with half-day leave.</summary>
    public static WorkTime Work(WorkTime usual, int part, IEnumerable<WorkTime> halfDays)
    {
        var split = Split(usual, halfDays);
        return part == First ? new WorkTime(split, usual.End, true) : new WorkTime(usual.Start, split, true);
    }

    /// <summary>The hours of the leave on a day with half-day leave.</summary>
    public static WorkTime Off(WorkTime usual, int part, IEnumerable<WorkTime> halfDays)
    {
        var split = Split(usual, halfDays);
        return part == First ? new WorkTime(usual.Start, split, true) : new WorkTime(split, usual.End, true);
    }

    /// <summary>
    /// Where the first half ends: at the end of the office's half-day working time with the same start
    /// (8:00 – 12:00 for 8:00 – 4:00), otherwise in the middle of the working time.
    /// </summary>
    private static TimeOnly Split(WorkTime usual, IEnumerable<WorkTime> halfDays) =>
        halfDays.FirstOrDefault(h => h.Start == usual.Start && h.End > usual.Start && h.End < usual.End)?.End
        ?? usual.Start.AddMinutes((int)(usual.End - usual.Start).TotalMinutes / 2);
}

/// <summary>One day of leave as saved: "Sick leave", or "Sick leave|1" for the first half and "|2" for the second.</summary>
public sealed record LeaveDay(string Type, int Part = LeavePart.Whole)
{
    public string Saved => Part == LeavePart.Whole ? Type : $"{Type}|{Part}";

    public static LeaveDay Parse(string saved) =>
        saved.EndsWith("|1") ? new(saved[..^2], LeavePart.First)
        : saved.EndsWith("|2") ? new(saved[..^2], LeavePart.Second)
        : new(saved);
}

/// <summary>A staff member's request for leave, and what an admin decided.</summary>
public sealed record LeaveRequest(string Id, int UserId, DateTime From, DateTime To, string Type, string? Reason, string Status,
    DateTime AskedAt, string? DecidedBy = null, DateTime? DecidedAt = null, string? Note = null, int Part = LeavePart.Whole)
{
    public double Days => Part == LeavePart.Whole ? (To - From).Days + 1 : 0.5;
    public string Kind => Type + LeavePart.Suffix(Part);
    public string StatusText => Status == LeaveStatus.Waiting ? "Waiting for approval" : Status;
}

public static class LeaveStatus
{
    public const string Waiting = "Waiting", Approved = "Approved", Rejected = "Rejected";
}

/// <summary>
/// Leave given to people by an admin (Settings, Leave), directly or by approving a staff member's request (My leave;
/// saved as "LeaveRequest:{id}", JSON): casual leave, sick leave and so on, day by day.
/// On a leave day the person is not counted absent, and a visit they still made is left out of every report.
/// Half a day of leave (first or second half) leaves the other half to work: see <see cref="LeavePart"/>.
/// Saved in the Settings table: "LeaveTypes" ("Casual leave;Sick leave") and one row per person and day,
/// "Leave:12:2026-12-14" = "Sick leave".
/// </summary>
public class LeaveService(IDbContextFactory<AttendanceDbContext> dbFactory)
{
    private const string TypesKey = "LeaveTypes";
    private const string Prefix = "Leave:";
    private const string RequestPrefix = "LeaveRequest:";
    private const string CountKey = "LeaveCountsDaysOff";

    private volatile bool _countsDaysOff;

    /// <summary>
    /// True when weekly days off and holidays inside a leave count as leave days (1 to 10 December is 10 days);
    /// false, as at first, when they are skipped (8 days with a Friday and a Saturday off).
    /// </summary>
    public bool CountsDaysOff => _countsDaysOff;

    public async Task SaveCountsDaysOffAsync(bool counts)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await SetAsync(db, CountKey, counts ? "1" : "0");
        await db.SaveChangesAsync();
        _countsDaysOff = counts;
    }

    /// <summary>How many days of leave these dates are: see <see cref="CountsDaysOff"/>. Half a day is 0.5.</summary>
    public double Count(DateTime from, DateTime to, int part, HolidayService holidays)
    {
        var days = 0;
        for (var day = from.Date; day <= to.Date; day = day.AddDays(1))
        {
            if (_countsDaysOff || holidays.IsWorkingDay(day))
                days++;
        }
        return part == LeavePart.Whole ? days : days * 0.5;
    }
    public const int MaxReasonLength = 200;
    public const int MaxDaysAtOnce = 60;
    public const int MaxTypeLength = 40;
    public const int MaxTypes = 20;

    private static readonly string[] DefaultTypes = ["Casual leave", "Sick leave", "Annual leave", "Unpaid leave"];

    private volatile IReadOnlyList<string> _types = DefaultTypes;
    private volatile IReadOnlyDictionary<(int UserId, DateTime Day), LeaveDay> _days = new Dictionary<(int, DateTime), LeaveDay>();

    private volatile IReadOnlyList<LeaveRequest> _requests = [];

    /// <summary>Every request, in no order.</summary>
    public IReadOnlyList<LeaveRequest> Requests => _requests;

    /// <summary>The requests an admin still has to decide, oldest first.</summary>
    public IReadOnlyList<LeaveRequest> Waiting => _requests.Where(r => r.Status == LeaveStatus.Waiting).OrderBy(r => r.AskedAt).ToList();

    /// <summary>"Mon, 14-Dec-2026" or "Mon, 14-Dec – Wed, 16-Dec-2026".</summary>
    public static string DatesText(DateTime from, DateTime to) =>
        from.Date == to.Date ? $"{from:ddd, dd-MMM-yyyy}" : $"{from:ddd, dd-MMM} – {to:ddd, dd-MMM-yyyy}";

    /// <summary>A staff member asks for leave. Returns an error text, or null when the request waits for an admin.</summary>
    public async Task<string?> RequestAsync(int userId, DateTime from, DateTime to, string? type, string? reason, DateTime now,
        int part = LeavePart.Whole)
    {
        if (Check(from, to, type, part) is { } problem)
            return problem;
        reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (reason?.Length > MaxReasonLength)
            return $"Keep the reason to {MaxReasonLength} characters.";
        if (_requests.Any(r => r.UserId == userId && r.Status == LeaveStatus.Waiting && r.From <= to.Date && r.To >= from.Date))
            return "You already have a request waiting for these dates.";
        await using var db = await dbFactory.CreateDbContextAsync();
        if (!await db.Users.AnyAsync(u => u.Id == userId && u.Role == Roles.Staff))
            return "Only staff can ask for leave.";
        var request = new LeaveRequest(Guid.NewGuid().ToString("N")[..12], userId, from.Date, to.Date, type!, reason, LeaveStatus.Waiting, now, Part: part);
        db.Settings.Add(new Setting { Key = RequestPrefix + request.Id, Value = System.Text.Json.JsonSerializer.Serialize(request) });
        await db.SaveChangesAsync();
        _requests = [.. _requests, request];
        return null;
    }

    /// <summary>The staff member takes back a request that is still waiting.</summary>
    public async Task<string?> CancelAsync(string id, int userId)
    {
        if (_requests.FirstOrDefault(r => r.Id == id && r.UserId == userId) is not { Status: LeaveStatus.Waiting })
            return "This request was already decided.";
        await using var db = await dbFactory.CreateDbContextAsync();
        if (await db.Settings.FindAsync(RequestPrefix + id) is { } row)
            db.Settings.Remove(row);
        await db.SaveChangesAsync();
        _requests = _requests.Where(r => r.Id != id).ToList();
        return null;
    }

    /// <summary>
    /// An admin approves a waiting request (the days become leave) or rejects it; not their own request
    /// (<paramref name="byUserId"/> is who decides). Returns an error text, or null when done.
    /// </summary>
    public async Task<string?> DecideAsync(string id, bool approve, string by, string? note, DateTime now, int byUserId = 0)
    {
        if (_requests.FirstOrDefault(r => r.Id == id) is not { Status: LeaveStatus.Waiting } request)
            return "This request was already decided or cancelled.";
        if (request.UserId == byUserId)
            return "This is your own request: the super admin or another admin decides it.";
        note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (note?.Length > MaxReasonLength)
            return $"Keep the note to {MaxReasonLength} characters.";
        var decided = request with { Status = approve ? LeaveStatus.Approved : LeaveStatus.Rejected, DecidedBy = by, DecidedAt = now, Note = note };
        await using var db = await dbFactory.CreateDbContextAsync();
        var all = new Dictionary<(int, DateTime), LeaveDay>(_days);
        if (approve)
        {
            var leaveDay = new LeaveDay(request.Type, request.Part);
            for (var day = request.From; day <= request.To; day = day.AddDays(1))
            {
                await SetAsync(db, Key(request.UserId, day), leaveDay.Saved);
                all[(request.UserId, day)] = leaveDay;
            }
        }
        await SetAsync(db, RequestPrefix + id, System.Text.Json.JsonSerializer.Serialize(decided));
        await db.SaveChangesAsync();
        _days = all;
        _requests = _requests.Select(r => r.Id == id ? decided : r).ToList();
        return null;
    }

    /// <summary>What is wrong with these dates and this kind of leave, or null.</summary>
    private string? Check(DateTime from, DateTime to, string? type, int part)
    {
        if (!_types.Contains(type))
            return "Choose the kind of leave from the list.";
        (from, to) = (from.Date, to.Date);
        if (part is not (LeavePart.Whole or LeavePart.First or LeavePart.Second))
            return "Choose whole day, first half or second half.";
        if (part != LeavePart.Whole && from != to)
            return "Half a day of leave is for one day: make From and To the same.";
        if (from.Year is < 2000 or > 2100 || to.Year is < 2000 or > 2100)
            return "Choose the dates of the leave.";
        if (to < from)
            return "The last day must not be before the first.";
        return (to - from).Days >= MaxDaysAtOnce ? $"At most {MaxDaysAtOnce} days at once." : null;
    }

    /// <summary>The kinds of leave to choose from.</summary>
    public IReadOnlyList<string> Types => _types;

    /// <summary>Reads everything into memory (at start-up).</summary>
    public async Task LoadAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var rows = await db.Settings.AsNoTracking().Where(s => s.Key == TypesKey || s.Key == CountKey || s.Key.StartsWith(Prefix) || s.Key.StartsWith(RequestPrefix)).ToListAsync();
        var days = new Dictionary<(int, DateTime), LeaveDay>();
        var requests = new List<LeaveRequest>();
        foreach (var row in rows)
        {
            if (row.Key.StartsWith(RequestPrefix))
            {
                try
                {
                    if (System.Text.Json.JsonSerializer.Deserialize<LeaveRequest>(row.Value) is { } request)
                        requests.Add(request);
                }
                catch (System.Text.Json.JsonException)
                {
                }
                continue;
            }
            if (row.Key == CountKey)
            {
                _countsDaysOff = row.Value == "1";
                continue;
            }
            if (row.Key == TypesKey)
            {
                var types = row.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (types.Length > 0)
                    _types = types;
                continue;
            }
            var parts = row.Key.Split(':');
            if (parts.Length == 3 && int.TryParse(parts[1], out var user)
                && DateTime.TryParseExact(parts[2], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                days[(user, day)] = LeaveDay.Parse(row.Value);
        }
        _days = days;
        _requests = requests;
    }

    /// <summary>The kind of leave the person has that day, or null.</summary>
    public string? TypeOn(int userId, DateTime day) => _days.GetValueOrDefault((userId, day.Date))?.Type;

    /// <summary>True when the whole day is leave (half a day of leave is a working day).</summary>
    public bool IsOnLeave(int userId, DateTime day) => _days.GetValueOrDefault((userId, day.Date)) is { Part: LeavePart.Whole };

    /// <summary>The half that is leave that day (<see cref="LeavePart.First"/> or Second), otherwise 0.</summary>
    public int HalfOn(int userId, DateTime day) => _days.GetValueOrDefault((userId, day.Date))?.Part ?? LeavePart.Whole;

    /// <summary>
    /// Leave that touches <paramref name="from"/> to <paramref name="to"/>, of one person or of everyone: days in a
    /// row of one kind are one line (half days each their own). Newest first.
    /// </summary>
    public List<LeaveRun> Runs(DateTime from, DateTime to, int? userId = null)
    {
        var runs = new List<LeaveRun>();
        foreach (var person in _days.Where(d => userId is null || d.Key.UserId == userId).GroupBy(d => d.Key.UserId))
        {
            LeaveRun? run = null;
            foreach (var day in person.OrderBy(d => d.Key.Day))
            {
                if (run is not null && run.Part == LeavePart.Whole && day.Value.Part == LeavePart.Whole && run.Type == day.Value.Type
                    && run.To.AddDays(1) == day.Key.Day)
                {
                    run = run with { To = day.Key.Day };
                    continue;
                }
                if (run is not null)
                    runs.Add(run);
                run = new LeaveRun(person.Key, day.Key.Day, day.Key.Day, day.Value.Type, day.Value.Part);
            }
            if (run is not null)
                runs.Add(run);
        }
        return runs.Where(r => r.To >= from.Date && r.From <= to.Date).OrderByDescending(r => r.From).ThenBy(r => r.UserId).ToList();
    }

    /// <summary>The years that have leave, oldest first.</summary>
    public List<int> Years() => _days.Keys.Select(d => d.Day.Year).Distinct().Order().ToList();

    /// <summary>
    /// Gives a staff member leave of this kind on every day from <paramref name="from"/> to <paramref name="to"/>
    /// (a day that already is leave gets the new kind), or half of one day. Returns an error text, or null when saved.
    /// </summary>
    public async Task<string?> AddAsync(int userId, DateTime from, DateTime to, string? type, int part = LeavePart.Whole)
    {
        if (Check(from, to, type, part) is { } problem)
            return problem;
        var kind = new LeaveDay(type!, part);
        (from, to) = (from.Date, to.Date);
        await using var db = await dbFactory.CreateDbContextAsync();
        if (!await db.Users.AnyAsync(u => u.Id == userId && u.Role == Roles.Staff))
            return "Choose a person.";
        var all = new Dictionary<(int, DateTime), LeaveDay>(_days);
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            await SetAsync(db, Key(userId, day), kind.Saved);
            all[(userId, day)] = kind;
        }
        await db.SaveChangesAsync();
        _days = all;
        return null;
    }

    /// <summary>Takes the person's leave from <paramref name="from"/> to <paramref name="to"/> away: ordinary days again.</summary>
    public async Task RemoveAsync(int userId, DateTime from, DateTime to)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var all = new Dictionary<(int, DateTime), LeaveDay>(_days);
        for (var day = from.Date; day <= to.Date && (day - from.Date).Days < 3 * MaxDaysAtOnce; day = day.AddDays(1))
        {
            if (all.Remove((userId, day)) && await db.Settings.FindAsync(Key(userId, day)) is { } row)
                db.Settings.Remove(row);
        }
        await db.SaveChangesAsync();
        _days = all;
    }

    /// <summary>Saves the kinds of leave. Leave already given keeps the kind it has. Returns an error text, or null when saved.</summary>
    public async Task<string?> SaveTypesAsync(IEnumerable<string> types)
    {
        var list = types.Select(t => t.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count == 0)
            return "Keep at least one kind of leave.";
        if (list.Count > MaxTypes)
            return $"Keep at most {MaxTypes} kinds of leave.";
        if (list.Any(t => t.Length > MaxTypeLength || t.Contains(';') || t.Contains('|')))
            return $"Keep a name to {MaxTypeLength} characters, without ; or |.";
        await using var db = await dbFactory.CreateDbContextAsync();
        await SetAsync(db, TypesKey, string.Join(';', list));
        await db.SaveChangesAsync();
        _types = list;
        return null;
    }

    private static string Key(int userId, DateTime day) => $"{Prefix}{userId}:{day:yyyy-MM-dd}";

    private static async Task SetAsync(AttendanceDbContext db, string key, string value)
    {
        var row = await db.Settings.FindAsync(key);
        if (row is null)
            db.Settings.Add(new Setting { Key = key, Value = value });
        else
            row.Value = value;
    }
}
