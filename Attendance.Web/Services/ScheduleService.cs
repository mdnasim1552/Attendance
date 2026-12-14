using System.Collections.Concurrent;
using System.Globalization;
using Attendance.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace Attendance.Web.Services;

/// <summary>Working hours: from, to, and whether it is the shorter day of a half-day leave.</summary>
public sealed record WorkTime(TimeOnly Start, TimeOnly End, bool HalfDay = false)
{
    /// <summary>"8:00 AM – 4:00 PM".</summary>
    public string Text => $"{Start:h:mm tt} – {End:h:mm tt}";

    /// <summary>How it is saved and chosen in lists: "08:00-16:00".</summary>
    public string Key => $"{Start:HH\\:mm}-{End:HH\\:mm}";

    public bool SameHours(WorkTime other) => Start == other.Start && End == other.End;

    public static WorkTime? Parse(string? key, bool halfDay = false)
    {
        var parts = (key ?? "").Split('-', StringSplitOptions.TrimEntries);
        return parts.Length == 2
            && TimeOnly.TryParseExact(parts[0], "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
            && TimeOnly.TryParseExact(parts[1], "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end)
            && end > start
            ? new WorkTime(start, end, halfDay)
            : null;
    }
}

/// <summary>
/// The working times of the office: the ones people can have (full days first: the first is what a person has
/// until another is chosen), how many minutes late or early still count as on time, and whether staff may choose
/// their own working time and half days.
/// </summary>
public sealed record ScheduleSettings(IReadOnlyList<WorkTime> Times, int GraceMinutes, bool StaffSetOwn)
{
    public static ScheduleSettings Default { get; } = new(
    [
        new(new(8, 0), new(16, 0)), new(new(9, 0), new(16, 0)),
        new(new(8, 0), new(12, 0), true), new(new(9, 0), new(13, 0), true),
        new(new(12, 0), new(16, 0), true), new(new(13, 0), new(17, 0), true)
    ], 0, true);

    public IEnumerable<WorkTime> FullDays => Times.Where(t => !t.HalfDay);
    public IEnumerable<WorkTime> HalfDays => Times.Where(t => t.HalfDay);
}

/// <summary>A person's usual working time from a day on (until the next change).</summary>
public sealed record UsualChange(DateTime From, WorkTime Time);

/// <summary>A half-day leave: that day the person works these hours instead of their usual ones.</summary>
public sealed record HalfDay(int UserId, DateTime Day, WorkTime Time);

/// <summary>
/// Who works when: each person's usual working time and their half days. Set by the super admin (Settings) or,
/// if allowed, by the person. A usual time starts on a day and is kept with its date, so a change never alters
/// how earlier days are judged. People can also be left out of the Late / early report.
/// Saved in the Settings table: "WorkTimes" (the list), "Time:12" (a person's usual times:
/// "2026-12-01=08:00-16:00;2027-01-05=09:00-16:00"), "Half:12:2026-12-14" (a person's half day),
/// "LateEarlyOff" (the people left out: "3,5").
/// </summary>
public class ScheduleService(IDbContextFactory<AttendanceDbContext> dbFactory)
{
    private const string TimesKey = "WorkTimes";
    private const string GraceKey = "WorkGraceMinutes";
    private const string StaffSetOwnKey = "WorkStaffSetOwn";
    private const string UsualPrefix = "Time:";
    private const string HalfPrefix = "Half:";
    private const string ExemptKey = "LateEarlyOff";
    public const int MaxGraceMinutes = 120;

    private volatile ScheduleSettings _current = ScheduleSettings.Default;
    private readonly ConcurrentDictionary<int, IReadOnlyList<UsualChange>> _usual = new(); // each list oldest first
    private volatile IReadOnlySet<int> _exempt = new HashSet<int>();

    public ScheduleSettings Current => _current;

    /// <summary>Reads the list and everyone's usual time into memory (at start-up).</summary>
    public async Task LoadAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var rows = await db.Settings.AsNoTracking()
            .Where(s => s.Key == TimesKey || s.Key == GraceKey || s.Key == StaffSetOwnKey || s.Key == ExemptKey || s.Key.StartsWith(UsualPrefix))
            .ToDictionaryAsync(s => s.Key, s => s.Value);
        var d = ScheduleSettings.Default;
        var times = rows.TryGetValue(TimesKey, out var text) ? ParseTimes(text) : [];
        _current = new ScheduleSettings(
            times.Any(t => !t.HalfDay) ? times : d.Times,
            int.TryParse(rows.GetValueOrDefault(GraceKey), out var grace) ? Math.Clamp(grace, 0, MaxGraceMinutes) : d.GraceMinutes,
            rows.TryGetValue(StaffSetOwnKey, out var own) ? own == "true" : d.StaffSetOwn);
        _usual.Clear();
        foreach (var (key, value) in rows)
        {
            if (key.StartsWith(UsualPrefix) && int.TryParse(key.AsSpan(UsualPrefix.Length), out var userId) && ParseUsual(value) is { Count: > 0 } changes)
                _usual[userId] = changes;
        }
        _exempt = ParseIds(rows.GetValueOrDefault(ExemptKey));
    }

    /// <summary>Saves the list of working times and the two rules. Returns an error text, or null when saved.</summary>
    public async Task<string?> SaveSettingsAsync(ScheduleSettings settings)
    {
        var times = settings.Times.DistinctBy(t => (t.Key, t.HalfDay)).OrderBy(t => t.HalfDay).ThenBy(t => t.Start).ThenBy(t => t.End).ToList();
        if (times.Any(t => t.End <= t.Start))
            return "A working time must end after it starts.";
        if (!times.Any(t => !t.HalfDay))
            return "Keep at least one full-day working time.";
        if (times.Count > 30)
            return "Keep at most 30 working times.";
        if (settings.GraceMinutes is < 0 or > MaxGraceMinutes)
            return $"The allowed minutes must be from 0 to {MaxGraceMinutes}.";
        settings = settings with { Times = times };

        await using var db = await dbFactory.CreateDbContextAsync();
        await SetAsync(db, TimesKey, string.Join(';', times.Select(t => (t.HalfDay ? "h" : "") + t.Key)));
        await SetAsync(db, GraceKey, settings.GraceMinutes.ToString(CultureInfo.InvariantCulture));
        await SetAsync(db, StaffSetOwnKey, settings.StaffSetOwn ? "true" : "false");
        await db.SaveChangesAsync();
        _current = settings;
        return null;
    }

    /// <summary>
    /// The person's usual working time on <paramref name="day"/>: the last one that started on or before it,
    /// otherwise (nothing chosen yet, or the day is before their first one) the first full day of the list.
    /// </summary>
    public WorkTime UsualFor(int userId, DateTime day) =>
        UsualChanges(userId).LastOrDefault(c => c.From <= day.Date)?.Time ?? _current.FullDays.First();

    /// <summary>The person's usual times with the day each started, oldest first (empty: nothing chosen yet).</summary>
    public IReadOnlyList<UsualChange> UsualChanges(int userId) => _usual.TryGetValue(userId, out var changes) ? changes : [];

    /// <summary>
    /// Gives these people a usual working time (one of the full days of the list) from <paramref name="from"/> on.
    /// Earlier days keep the time they had; a change that was planned for a later day is replaced.
    /// </summary>
    public async Task<string?> SetUsualAsync(IReadOnlyCollection<int> userIds, string? timeKey, DateTime from)
    {
        if (_current.FullDays.FirstOrDefault(t => t.Key == timeKey) is not { } time)
            return "Choose a working time from the list.";
        if (from.Year is < 2000 or > 2100)
            return "Choose the date it starts.";
        await using var db = await dbFactory.CreateDbContextAsync();
        var staff = await StaffAsync(db, userIds);
        if (staff.Count == 0)
            return "Tick at least one person.";
        var updated = new Dictionary<int, IReadOnlyList<UsualChange>>();
        foreach (var id in staff)
        {
            var changes = UsualChanges(id).Where(c => c.From < from.Date).ToList();
            if (changes.Count == 0 || !changes[^1].Time.SameHours(time))
                changes.Add(new UsualChange(from.Date, time));
            updated[id] = changes;
            await SetAsync(db, UsualPrefix + id, string.Join(';', changes.Select(c => $"{c.From:yyyy-MM-dd}={c.Time.Key}")));
        }
        await db.SaveChangesAsync();
        foreach (var (id, changes) in updated)
            _usual[id] = changes;
        return null;
    }

    /// <summary>True for people left out of the Late / early report.</summary>
    public bool IsExempt(int userId) => _exempt.Contains(userId);

    /// <summary>Leaves these people out of the Late / early report, or puts them back in.</summary>
    public async Task<string?> SetExemptAsync(IReadOnlyCollection<int> userIds, bool exempt)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var staff = await StaffAsync(db, userIds);
        if (staff.Count == 0)
            return "Tick at least one person.";
        var all = new HashSet<int>(_exempt);
        if (exempt)
            all.UnionWith(staff);
        else
            all.ExceptWith(staff);
        await SetAsync(db, ExemptKey, string.Join(',', all.Order()));
        await db.SaveChangesAsync();
        _exempt = all;
        return null;
    }

    /// <summary>
    /// Gives these people a half day on <paramref name="day"/> (one of the half days of the list), or with no time
    /// removes it: they work their usual hours again.
    /// </summary>
    public async Task<string?> SetHalfDayAsync(IReadOnlyCollection<int> userIds, DateTime day, string? timeKey)
    {
        WorkTime? time = null;
        if (timeKey is not null && (time = _current.HalfDays.FirstOrDefault(t => t.Key == timeKey)) is null)
            return "Choose a half-day time from the list.";
        await using var db = await dbFactory.CreateDbContextAsync();
        var staff = await StaffAsync(db, userIds);
        if (staff.Count == 0)
            return "Tick at least one person.";
        foreach (var id in staff)
        {
            var key = HalfKey(id, day);
            if (time is not null)
                await SetAsync(db, key, time.Key);
            else if (await db.Settings.FindAsync(key) is { } row)
                db.Settings.Remove(row);
        }
        await db.SaveChangesAsync();
        return null;
    }

    /// <summary>Half days from <paramref name="from"/> to <paramref name="to"/>, of one person or of everyone.</summary>
    public async Task<List<HalfDay>> GetHalfDaysAsync(DateTime from, DateTime to, int? userId = null)
    {
        var prefix = userId is int id ? $"{HalfPrefix}{id}:" : HalfPrefix;
        await using var db = await dbFactory.CreateDbContextAsync();
        var rows = await db.Settings.AsNoTracking().Where(s => s.Key.StartsWith(prefix)).ToListAsync();
        var list = new List<HalfDay>();
        foreach (var row in rows)
        {
            var parts = row.Key.Split(':');
            if (parts.Length == 3 && int.TryParse(parts[1], out var user)
                && DateTime.TryParseExact(parts[2], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                && day >= from.Date && day <= to.Date && WorkTime.Parse(row.Value, halfDay: true) is { } time)
                list.Add(new HalfDay(user, day, time));
        }
        return list.OrderBy(h => h.Day).ThenBy(h => h.UserId).ToList();
    }

    /// <summary>"2026-12-01=08:00-16:00;2027-01-05=09:00-16:00"; a time without a date counts from the start.</summary>
    private static List<UsualChange> ParseUsual(string value)
    {
        var changes = new List<UsualChange>();
        foreach (var item in value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var at = item.IndexOf('=');
            var from = DateTime.MinValue;
            if (at > 0 && !DateTime.TryParseExact(item[..at], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out from))
                continue;
            if (WorkTime.Parse(item[(at + 1)..]) is { } time)
                changes.Add(new UsualChange(from, time));
        }
        return changes.OrderBy(c => c.From).ToList();
    }

    private static HashSet<int> ParseIds(string? value) =>
        (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(text => int.TryParse(text, out var id) ? id : 0).Where(id => id > 0).ToHashSet();

    private static string HalfKey(int userId, DateTime day) => $"{HalfPrefix}{userId}:{day:yyyy-MM-dd}";

    private static List<WorkTime> ParseTimes(string text) =>
        text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(item => item.StartsWith('h') ? WorkTime.Parse(item[1..], halfDay: true) : WorkTime.Parse(item))
            .OfType<WorkTime>()
            .ToList();

    private static async Task<List<int>> StaffAsync(AttendanceDbContext db, IReadOnlyCollection<int> userIds) =>
        await db.Users.Where(u => u.Role == Roles.Staff && userIds.Contains(u.Id)).Select(u => u.Id).ToListAsync();

    private static async Task SetAsync(AttendanceDbContext db, string key, string value)
    {
        var row = await db.Settings.FindAsync(key);
        if (row is null)
            db.Settings.Add(new Setting { Key = key, Value = value });
        else
            row.Value = value;
    }
}
