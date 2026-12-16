using System.Globalization;
using Attendance.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace Attendance.Web.Services;

/// <summary>A day the office is closed, with what it is called ("Victory Day").</summary>
public sealed record Holiday(DateTime Day, string Name);

/// <summary>
/// The days nobody is expected at the office: the weekly days off and the holidays, both set by the super admin
/// (Settings, Holidays). Every other day is a working day: a person who does not come is absent. People can be left
/// out of the Absent report.
/// Saved in the Settings table: "WeeklyOffDays" ("5" = Friday, "5,6" = Friday and Saturday, "" = none),
/// "Holiday:2026-12-16" (that day's name), "AbsentOff" (the people left out: "3,5").
/// </summary>
public class HolidayService(IDbContextFactory<AttendanceDbContext> dbFactory)
{
    private const string OffDaysKey = "WeeklyOffDays";
    private const string HolidayPrefix = "Holiday:";
    private const string LeftOutKey = "AbsentOff";
    public const int MaxDaysAtOnce = 60;
    public const int MaxNameLength = 80;

    private volatile IReadOnlySet<DayOfWeek> _offDays = new HashSet<DayOfWeek> { DayOfWeek.Friday };
    private volatile IReadOnlyDictionary<DateTime, string> _holidays = new Dictionary<DateTime, string>();
    private volatile IReadOnlySet<int> _leftOut = new HashSet<int>();

    /// <summary>The days of the week the office is closed (Friday until the super admin chooses).</summary>
    public IReadOnlySet<DayOfWeek> OffDays => _offDays;

    /// <summary>"Friday", "Friday and Saturday" (the weekend from its first day on), or "none".</summary>
    public string OffDaysText => _offDays.Count == 0 ? "none" : Join(_offDays.OrderBy(d => ((int)d + 2) % 7).Select(d => d.ToString()));

    /// <summary>The week as the lists show it: Saturday first, as the office week runs.</summary>
    public static IReadOnlyList<DayOfWeek> WeekOrder { get; } =
        [DayOfWeek.Saturday, DayOfWeek.Sunday, DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday];

    /// <summary>Reads everything into memory (at start-up).</summary>
    public async Task LoadAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var rows = await db.Settings.AsNoTracking()
            .Where(s => s.Key == OffDaysKey || s.Key == LeftOutKey || s.Key.StartsWith(HolidayPrefix))
            .ToDictionaryAsync(s => s.Key, s => s.Value);
        if (rows.TryGetValue(OffDaysKey, out var days))
            _offDays = Numbers(days).Where(n => n is >= 0 and <= 6).Select(n => (DayOfWeek)n).ToHashSet();
        _leftOut = Numbers(rows.GetValueOrDefault(LeftOutKey)).Where(n => n > 0).ToHashSet();
        var holidays = new Dictionary<DateTime, string>();
        foreach (var (key, name) in rows)
        {
            if (key.StartsWith(HolidayPrefix)
                && DateTime.TryParseExact(key[HolidayPrefix.Length..], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                holidays[day] = name;
        }
        _holidays = holidays;
    }

    /// <summary>The holiday on that day, or null.</summary>
    public string? HolidayName(DateTime day) => _holidays.GetValueOrDefault(day.Date);

    /// <summary>Why nobody is expected that day ("Friday", "Victory Day"), or null on a working day.</summary>
    public string? DayOff(DateTime day) => HolidayName(day) ?? (_offDays.Contains(day.DayOfWeek) ? day.DayOfWeek.ToString() : null);

    public bool IsWorkingDay(DateTime day) => DayOff(day) is null;

    /// <summary>The holidays from <paramref name="from"/> to <paramref name="to"/>, oldest first.</summary>
    public List<Holiday> Holidays(DateTime from, DateTime to) =>
        _holidays.Where(h => h.Key >= from.Date && h.Key <= to.Date).OrderBy(h => h.Key).Select(h => new Holiday(h.Key, h.Value)).ToList();

    /// <summary>The years that have a holiday, oldest first.</summary>
    public List<int> HolidayYears() => _holidays.Keys.Select(d => d.Year).Distinct().Order().ToList();

    /// <summary>Saves the weekly days off. Returns an error text, or null when saved.</summary>
    public async Task<string?> SaveOffDaysAsync(IReadOnlyCollection<DayOfWeek> days)
    {
        var set = days.ToHashSet();
        if (set.Count == 7)
            return "Leave at least one working day in the week.";
        await using var db = await dbFactory.CreateDbContextAsync();
        await SetAsync(db, OffDaysKey, string.Join(',', set.Select(d => (int)d).Order()));
        await db.SaveChangesAsync();
        _offDays = set;
        return null;
    }

    /// <summary>
    /// Makes every day from <paramref name="from"/> to <paramref name="to"/> a holiday with this name (a day that
    /// already is one gets the new name). Returns an error text, or null when saved.
    /// </summary>
    public async Task<string?> AddHolidayAsync(DateTime from, DateTime to, string? name)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0)
            return "Give the holiday a name, for example Victory Day.";
        if (name.Length > MaxNameLength)
            return $"Keep the name to {MaxNameLength} characters.";
        (from, to) = (from.Date, to.Date);
        if (from.Year is < 2000 or > 2100 || to.Year is < 2000 or > 2100)
            return "Choose the date of the holiday.";
        if (to < from)
            return "The last day must not be before the first.";
        if ((to - from).Days >= MaxDaysAtOnce)
            return $"Add at most {MaxDaysAtOnce} days at once.";

        await using var db = await dbFactory.CreateDbContextAsync();
        var all = new Dictionary<DateTime, string>(_holidays);
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            await SetAsync(db, Key(day), name);
            all[day] = name;
        }
        await db.SaveChangesAsync();
        _holidays = all;
        return null;
    }

    /// <summary>Makes that day a working day again.</summary>
    public async Task RemoveHolidayAsync(DateTime day)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        if (await db.Settings.FindAsync(Key(day)) is { } row)
        {
            db.Settings.Remove(row);
            await db.SaveChangesAsync();
        }
        var all = new Dictionary<DateTime, string>(_holidays);
        all.Remove(day.Date);
        _holidays = all;
    }

    /// <summary>True for people left out of the Absent report.</summary>
    public bool IsLeftOut(int userId) => _leftOut.Contains(userId);

    /// <summary>Saves who is left out of the Absent report: exactly these people.</summary>
    public async Task SaveLeftOutAsync(IReadOnlyCollection<int> userIds)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var staff = await db.Users.Where(u => u.Role == Roles.Staff && userIds.Contains(u.Id)).Select(u => u.Id).ToListAsync();
        await SetAsync(db, LeftOutKey, string.Join(',', staff.Order()));
        await db.SaveChangesAsync();
        _leftOut = staff.ToHashSet();
    }

    /// <summary>"Friday", "Friday and Saturday", "Friday, Saturday and Sunday".</summary>
    public static string Join(IEnumerable<string> items)
    {
        var list = items.ToList();
        return list.Count <= 1 ? string.Concat(list) : $"{string.Join(", ", list.Take(list.Count - 1))} and {list[^1]}";
    }

    private static string Key(DateTime day) => $"{HolidayPrefix}{day:yyyy-MM-dd}";

    private static IEnumerable<int> Numbers(string? value) =>
        (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(text => int.TryParse(text, out var number) ? number : -1);

    private static async Task SetAsync(AttendanceDbContext db, string key, string value)
    {
        var row = await db.Settings.FindAsync(key);
        if (row is null)
            db.Settings.Add(new Setting { Key = key, Value = value });
        else
            row.Value = value;
    }
}
