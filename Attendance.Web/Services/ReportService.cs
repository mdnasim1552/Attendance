using System.Security.Claims;
using Attendance.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace Attendance.Web.Services;

/// <summary>
/// Who is looking. A staff member sees their own attendance, plus the people the super admin chose for them
/// (<paramref name="Others"/>, People page), or everyone's (chosen for them, or Settings lets all staff see everyone).
/// </summary>
public sealed record Viewer(int UserId, bool IsSuperAdmin, bool SeesEveryone, IReadOnlySet<int>? Others = null)
{
    /// <summary>True when the viewer sees someone besides themself: pages then show names and a person filter.</summary>
    public bool SeesOthers => SeesEveryone || Others is { Count: > 0 };

    public bool CanSee(int memberId) => SeesEveryone || memberId == UserId || Others?.Contains(memberId) == true;

    /// <summary>
    /// The one member to show, or null for all the viewer may see: the one asked for if allowed, the viewer
    /// themself if not allowed (or if they see nobody else).
    /// </summary>
    public int? Limit(int? memberId) => memberId switch
    {
        int id when CanSee(id) => id,
        not null => UserId,
        null => SeesOthers ? null : UserId
    };

    /// <summary>Everyone the viewer may see, themself included; null when they see everyone.</summary>
    public IReadOnlyList<int>? VisibleIds => SeesEveryone ? null : [UserId, .. Others ?? (IReadOnlySet<int>)new HashSet<int>()];
}

public sealed record VisitRow(int VisitId, int UserId, string Code, string Name, DateTime CheckIn, DateTime? CheckOut)
{
    public TimeSpan? Duration => CheckOut is DateTime o && o > CheckIn ? o - CheckIn : null;
}

/// <summary>One visit of a day: in, and out (null while still inside, or when no check-out was made).</summary>
public sealed record Session(DateTime In, DateTime? Out)
{
    public TimeSpan? Duration => Out is DateTime o && o > In ? o - In : null;
}

/// <summary>A member's day: every visit, in order.</summary>
public sealed record MemberDay(int UserId, string Code, string Name, DateTime Day, IReadOnlyList<Session> Sessions)
{
    public DateTime FirstIn => Sessions[0].In;
    public DateTime? LastOut => Sessions.Select(s => s.Out).Where(o => o is not null).Max();
    public TimeSpan Total => Sessions.Aggregate(TimeSpan.Zero, (sum, s) => sum + (s.Duration ?? TimeSpan.Zero));
    public int Open => Sessions.Count(s => s.Out is null);
}

/// <summary>A member's period: the days they came and the time spent.</summary>
public sealed record MemberSummary(int UserId, string Code, string Name, int Days, int Visits, TimeSpan Total, int Open,
    DateTime FirstDay, DateTime LastDay, TimeSpan AveragePerDay);

public sealed record MemberChoice(int UserId, string Code, string Name);

/// <summary>
/// A member's day against their working time (the usual one, or that day's half day): how late they came and how
/// early they left. <paramref name="Early"/> is null while it cannot be known: no check-out, or still inside today.
/// </summary>
public sealed record DayPunctuality(MemberDay Day, WorkTime Time, TimeSpan Late, TimeSpan? Early)
{
    public bool IsLate => Late > TimeSpan.Zero;
    public bool LeftEarly => Early > TimeSpan.Zero;
    public bool OnTime => !IsLate && Early == TimeSpan.Zero;
}

/// <summary>A member's period: how often and how long they were late or left early.</summary>
public sealed record PunctualitySummary(int UserId, string Code, string Name, int Days, int LateDays, TimeSpan LateTotal,
    int EarlyDays, TimeSpan EarlyTotal, int OnTimeDays);

public sealed record DayCount(DateTime Day, int Visits, int Members);

/// <summary>Attendance lists and reports, always limited to what the viewer may see.</summary>
public class ReportService(IDbContextFactory<AttendanceDbContext> dbFactory, SettingsService settings, AccessService access, ScheduleService schedule)
{
    public const int MaxDays = 366;

    public Viewer ViewerFor(ClaimsPrincipal user)
    {
        var id = int.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var value) ? value : 0;
        var admin = user.IsInRole(Roles.SuperAdmin);
        if (admin || settings.Current.MembersSeeEveryone)
            return new Viewer(id, admin, true);
        var rule = access.For(id);
        return new Viewer(id, false, rule.Everyone, rule.People);
    }

    /// <summary>Visits that checked in from <paramref name="from"/> to <paramref name="to"/> (whole days), newest first.</summary>
    public async Task<List<VisitRow>> GetVisitsAsync(Viewer viewer, DateTime from, DateTime to, int? memberId = null)
    {
        var (start, end) = Range(from, to);
        var limit = viewer.Limit(memberId);
        await using var db = await dbFactory.CreateDbContextAsync();
        var query = db.Visits.AsNoTracking().Where(v => v.CheckIn >= start && v.CheckIn < end);
        if (limit is int id)
            query = query.Where(v => v.UserId == id);
        else if (viewer.VisibleIds is { } visible)
            query = query.Where(v => visible.Contains(v.UserId));
        return await query.OrderByDescending(v => v.CheckIn)
            .Select(v => new VisitRow(v.Id, v.UserId, v.User.Login, v.User.Name, v.CheckIn, v.CheckOut))
            .ToListAsync();
    }

    /// <summary>Visits and members per day, every day of the period (0 for days without visits).</summary>
    public static List<DayCount> CountByDay(IEnumerable<VisitRow> visits, DateTime from, DateTime to)
    {
        var byDay = visits.GroupBy(v => v.CheckIn.Date).ToDictionary(g => g.Key, g => (g.Count(), g.Select(v => v.UserId).Distinct().Count()));
        var days = new List<DayCount>();
        for (var day = from.Date; day <= to.Date; day = day.AddDays(1))
        {
            var (count, members) = byDay.GetValueOrDefault(day);
            days.Add(new DayCount(day, count, members));
        }
        return days;
    }

    /// <summary>Each member's days with every visit, ordered by member and day.</summary>
    public async Task<List<MemberDay>> GetDailyReportAsync(Viewer viewer, DateTime from, DateTime to, int? memberId = null)
    {
        var visits = await GetVisitsAsync(viewer, from, to, memberId);
        return visits
            .GroupBy(v => (v.UserId, Day: v.CheckIn.Date))
            .Select(g =>
            {
                var first = g.First();
                var sessions = g.OrderBy(v => v.CheckIn).Select(v => new Session(v.CheckIn, v.CheckOut)).ToList();
                return new MemberDay(g.Key.UserId, first.Code, first.Name, g.Key.Day, sessions);
            })
            .OrderBy(d => d.Code).ThenBy(d => d.Day)
            .ToList();
    }

    /// <summary>
    /// Each attended day against the member's working time: late when the first check-in is after the start, left
    /// early when the last check-out is before the end (both beyond the allowed minutes). The working time is the
    /// one the member had on that day. Days without attendance, and people left out of the report, are not listed.
    /// </summary>
    public async Task<List<DayPunctuality>> GetPunctualityAsync(Viewer viewer, DateTime from, DateTime to, int? memberId = null)
    {
        var days = await GetDailyReportAsync(viewer, from, to, memberId);
        var halfDays = (await schedule.GetHalfDaysAsync(from, to)).ToDictionary(h => (h.UserId, h.Day), h => h.Time);
        var grace = TimeSpan.FromMinutes(schedule.Current.GraceMinutes);
        var now = settings.Now;
        return days.Where(d => !schedule.IsExempt(d.UserId))
            .Select(d => Judge(d, halfDays.GetValueOrDefault((d.UserId, d.Day)) ?? schedule.UsualFor(d.UserId, d.Day), grace, now))
            .ToList();
    }

    public static DayPunctuality Judge(MemberDay day, WorkTime time, TimeSpan grace, DateTime now)
    {
        var start = day.Day + time.Start.ToTimeSpan();
        var end = day.Day + time.End.ToTimeSpan();
        var late = day.FirstIn - start > grace ? day.FirstIn - start : TimeSpan.Zero;
        // Left early is known once the last visit has a check-out; today it can still change until the end time.
        TimeSpan? early = day.Open > 0 || day.LastOut is not DateTime lastOut ? null
            : end - lastOut > grace ? (day.Day == now.Date && now < end ? null : end - lastOut)
            : TimeSpan.Zero;
        return new DayPunctuality(day, time, late, early);
    }

    public static List<PunctualitySummary> SummarizePunctuality(IEnumerable<DayPunctuality> days) =>
        days.GroupBy(d => d.Day.UserId)
            .Select(g => new PunctualitySummary(g.Key, g.First().Day.Code, g.First().Day.Name, g.Count(),
                g.Count(d => d.IsLate), g.Aggregate(TimeSpan.Zero, (sum, d) => sum + d.Late),
                g.Count(d => d.LeftEarly), g.Aggregate(TimeSpan.Zero, (sum, d) => sum + (d.Early ?? TimeSpan.Zero)),
                g.Count(d => d.OnTime)))
            .OrderBy(s => s.Code)
            .ToList();

    public static List<MemberSummary> Summarize(IEnumerable<MemberDay> days) =>
        days.GroupBy(d => d.UserId)
            .Select(g =>
            {
                var list = g.OrderBy(d => d.Day).ToList();
                var total = list.Aggregate(TimeSpan.Zero, (sum, d) => sum + d.Total);
                var timedDays = list.Count(d => d.Total > TimeSpan.Zero);
                return new MemberSummary(g.Key, list[0].Code, list[0].Name, list.Count, list.Sum(d => d.Sessions.Count), total,
                    list.Sum(d => d.Open), list[0].Day, list[^1].Day,
                    timedDays == 0 ? TimeSpan.Zero : TimeSpan.FromMinutes(Math.Floor(total.TotalMinutes / timedDays)));
            })
            .OrderBy(s => s.Code)
            .ToList();

    /// <summary>Members the viewer may choose in reports: themself and whoever else they may see.</summary>
    public async Task<List<MemberChoice>> GetMemberChoicesAsync(Viewer viewer)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var query = db.Users.AsNoTracking().Where(u => u.Role == Roles.Staff);
        if (viewer.VisibleIds is { } visible)
            query = query.Where(u => visible.Contains(u.Id));
        return await query.OrderBy(u => u.Login).Select(u => new MemberChoice(u.Id, u.Login, u.Name)).ToListAsync();
    }

    /// <summary>Visits of today still without a check-out (members inside now, if they punch out when leaving).</summary>
    public async Task<List<VisitRow>> GetInsideNowAsync(Viewer viewer)
    {
        var today = settings.Today;
        var visits = await GetVisitsAsync(viewer, today, today);
        return visits.Where(v => v.CheckOut is null).ToList();
    }

    /// <summary>"1h 05m", "45m", "—".</summary>
    public static string FormatDuration(TimeSpan? duration) => duration switch
    {
        null => "—",
        { TotalMinutes: < 1 } => "0m",
        { TotalHours: < 1 } d => $"{(int)d.TotalMinutes}m",
        TimeSpan d => $"{(int)d.TotalHours}h {d.Minutes:00}m"
    };

    private static (DateTime Start, DateTime End) Range(DateTime from, DateTime to)
    {
        if (to.Date < from.Date)
            (from, to) = (to, from);
        if ((to.Date - from.Date).TotalDays >= MaxDays)
            throw new InvalidOperationException($"Choose at most {MaxDays} days.");
        return (from.Date, to.Date.AddDays(1));
    }
}

/// <summary>Excel file of the report: a summary per member, each day, and every visit.</summary>
public static class ReportExcel
{
    public static string FileName(DateTime from, DateTime to, string? memberCode) =>
        $"Attendance {(memberCode is null ? "" : memberCode + " ")}{from:yyyy-MM-dd} to {to:yyyy-MM-dd}.xlsx";

    public static byte[] Build(IReadOnlyList<MemberDay> days, DateTime from, DateTime to, string officeName, string? memberText)
    {
        var period = from.Date == to.Date ? $"{from:dd-MMM-yyyy}" : $"{from:dd-MMM-yyyy} to {to:dd-MMM-yyyy}";

        var summary = new XlsxSheet("Summary");
        summary.ColumnWidths.AddRange(new double[] { 13, 26, 9, 9, 13, 13, 13, 14, 14 });
        summary.Row(new XlsxCell($"{officeName} - Attendance report", XlsxStyle.Title))
            .Row(T("Period"), T(period))
            .Row(T("Staff"), T(memberText ?? "All staff"))
            .Blank()
            .Row(H("ID"), H("Name"), H("Days"), H("Visits"), H("Total time"), H("Avg / day"), H("No check-out"), H("First day"), H("Last day"));
        summary.FrozenRows = summary.Rows.Count;
        foreach (var s in ReportService.Summarize(days))
            summary.Row(T(s.Code), T(s.Name), I(s.Days), I(s.Visits), T(ReportService.FormatDuration(s.Total)),
                T(ReportService.FormatDuration(s.AveragePerDay)), I(s.Open), T(s.FirstDay.ToString("dd-MMM-yyyy")), T(s.LastDay.ToString("dd-MMM-yyyy")));

        var daily = new XlsxSheet("Daily") { FrozenRows = 1 };
        daily.ColumnWidths.AddRange(new double[] { 13, 26, 16, 8, 11, 11, 12, 13, 60 });
        daily.Row(H("ID"), H("Name"), H("Date"), H("Visits"), H("First in"), H("Last out"), H("Total time"), H("Total minutes"), H("Visits (in - out)"));
        foreach (var d in days)
            daily.Row(T(d.Code), T(d.Name), T(d.Day.ToString("dd-MMM-yyyy ddd")), I(d.Sessions.Count), T(d.FirstIn.ToString("h:mm tt")),
                T(d.LastOut?.ToString("h:mm tt") ?? "—"), T(ReportService.FormatDuration(d.Total)), I((int)d.Total.TotalMinutes),
                T(string.Join(";  ", d.Sessions.Select(s => $"{s.In:h:mm tt} - {s.Out?.ToString("h:mm tt") ?? "no check-out"}"))));

        var visits = new XlsxSheet("Visits") { FrozenRows = 1 };
        visits.ColumnWidths.AddRange(new double[] { 13, 26, 16, 6, 11, 11, 12, 10, 14 });
        visits.Row(H("ID"), H("Name"), H("Date"), H("#"), H("In"), H("Out"), H("Time inside"), H("Minutes"), H("Note"));
        foreach (var d in days)
            for (var i = 0; i < d.Sessions.Count; i++)
            {
                var s = d.Sessions[i];
                visits.Row(T(d.Code), T(d.Name), T(d.Day.ToString("dd-MMM-yyyy ddd")), I(i + 1), T(s.In.ToString("h:mm tt")),
                    T(s.Out?.ToString("h:mm tt") ?? "—"), T(ReportService.FormatDuration(s.Duration)),
                    s.Duration is TimeSpan t ? I((int)t.TotalMinutes) : T(null),
                    T(s.Out is null ? "No check-out" : null));
            }

        return XlsxWriter.Write(new[] { summary, daily, visits });
    }

    private static XlsxCell H(string text) => new(text, XlsxStyle.Header);
    private static XlsxCell T(string? text) => new(text);
    private static XlsxCell I(int value) => new(value, XlsxStyle.Integer);
}
