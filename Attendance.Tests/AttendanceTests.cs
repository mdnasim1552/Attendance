using System.Security.Claims;
using Attendance.Web.Data;
using Attendance.Web.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Attendance.Tests;

/// <summary>A database in memory (made by the real migrations) and the website's services, at a fixed office time.</summary>
public sealed class TestApp : IDisposable, IDbContextFactory<AttendanceDbContext>
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly DbContextOptions<AttendanceDbContext> _options;

    public TestApp()
    {
        _connection.Open();
        _options = new DbContextOptionsBuilder<AttendanceDbContext>().UseSqlite(_connection).Options;
        using var db = CreateDbContext();
        db.Database.Migrate();
        Clock = new FixedTime(new DateTimeOffset(2026, 12, 10, 4, 0, 0, TimeSpan.Zero)); // 10:00 in Dhaka
        Settings = new SettingsService(this, Clock);
        Settings.LoadAsync().GetAwaiter().GetResult();
        Accounts = new AccountService(this, Settings, new MemoryCache(new MemoryCacheOptions()));
        Bridge = new BridgeService(this, Settings);
        Access = new AccessService(this);
        Schedule = new ScheduleService(this);
        Holidays = new HolidayService(this);
        Leave = new LeaveService(this);
        Reports = new ReportService(this, Settings, Access, Schedule, Holidays, Leave);
    }

    public FixedTime Clock { get; }
    public SettingsService Settings { get; }
    public AccountService Accounts { get; }
    public BridgeService Bridge { get; }
    public AccessService Access { get; }
    public ScheduleService Schedule { get; }
    public HolidayService Holidays { get; }
    public LeaveService Leave { get; }
    public ReportService Reports { get; }

    public AttendanceDbContext CreateDbContext() => new(_options);

    /// <summary>Users as the machine has them: (machine number, name).</summary>
    public Task<UsersResult> StaffAsync(params (string Pin, string Name)[] users) =>
        Bridge.ReceiveUsersAsync(new BridgeUsers(users.Select(u => new BridgeUser(u.Pin, u.Name)).ToList()), "test");

    public Task<PunchesResult> PunchAsync(params (string Pin, DateTime Time)[] punches) =>
        Bridge.ReceivePunchesAsync(new BridgePunches(punches.Select(p => new BridgePunch(p.Pin, p.Time)).ToList()), "test");

    public async Task<int> UserIdAsync(string code)
    {
        await using var db = CreateDbContext();
        return await db.Users.Where(u => u.Login == code).Select(u => u.Id).SingleAsync();
    }

    public async Task<List<(DateTime In, DateTime? Out)>> VisitsAsync(string code)
    {
        await using var db = CreateDbContext();
        return (await db.Visits.Where(v => v.User.Login == code).OrderBy(v => v.CheckIn).Select(v => new { v.CheckIn, v.CheckOut }).ToListAsync())
            .Select(v => (v.CheckIn, v.CheckOut)).ToList();
    }

    public ClaimsPrincipal PrincipalOf(AppUser user) => AccountService.Principal(user, "test");

    public void Dispose() => _connection.Dispose();
}

public sealed class FixedTime(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}

public class SignInTests
{
    [Fact]
    public async Task Staff_sign_in_with_name_and_ID_then_must_change_password()
    {
        using var app = new TestApp();
        await app.StaffAsync(("3", "Rifat.Hasan"));

        var byName = await app.Accounts.CheckAsync("rifat hasan", "M00003", "1.1.1.1");
        Assert.True(byName.Success, byName.Error);
        Assert.True(byName.User!.MustChangePassword);
        Assert.Equal(AccountService.PasswordMustChange, app.PrincipalOf(byName.User).FindFirst(AccountService.PasswordClaim)!.Value);
        Assert.True((await app.Accounts.CheckAsync("m00003", "M00003", null)).Success);   // the ID works as user name too
        Assert.False((await app.Accounts.CheckAsync("Rifat Hasan", "m00003x", null)).Success);

        var id = byName.User.Id;
        Assert.Equal("Your password cannot be your ID or your name.", await app.Accounts.ChangePasswordAsync(id, "M00003", "M00003", "M00003"));
        Assert.Equal("The two new passwords are not the same.", await app.Accounts.ChangePasswordAsync(id, "M00003", "strong-pass", "strong-pas"));
        Assert.Equal("The current password is wrong.", await app.Accounts.ChangePasswordAsync(id, "nope", "strong-pass", "strong-pass"));
        Assert.Null(await app.Accounts.ChangePasswordAsync(id, "M00003", "strong-pass", "strong-pass"));

        Assert.False((await app.Accounts.CheckAsync("Rifat Hasan", "M00003", null)).Success);
        var again = await app.Accounts.CheckAsync("Rifat Hasan", "strong-pass", null);
        Assert.False(again.User!.MustChangePassword);
        Assert.Null(await app.Accounts.FindValidAsync(app.PrincipalOf(byName.User)));   // older sessions signed out
        Assert.NotNull(await app.Accounts.FindValidAsync(app.PrincipalOf(again.User)));
    }

    [Fact]
    public async Task Five_wrong_passwords_lock_the_account_for_15_minutes()
    {
        using var app = new TestApp();
        await app.StaffAsync(("1", "Yasin Arafat"));
        for (var i = 0; i < AccountService.MaxFailedLogins; i++)
            await app.Accounts.CheckAsync("Yasin Arafat", "wrong", null);

        var locked = await app.Accounts.CheckAsync("Yasin Arafat", "M00001", null);
        Assert.StartsWith("Too many wrong passwords", locked.Error);

        app.Clock.Now = app.Clock.Now.AddMinutes(16);
        Assert.True((await app.Accounts.CheckAsync("Yasin Arafat", "M00001", null)).Success);
    }

    [Fact]
    public async Task Many_wrong_tries_from_one_address_are_stopped()
    {
        using var app = new TestApp();
        await app.StaffAsync(("1", "Yasin Arafat"));
        for (var i = 0; i < AccountService.MaxFailuresPerAddress; i++)
            await app.Accounts.CheckAsync($"Nobody {i}", "M00001", "9.9.9.9");

        Assert.StartsWith("Too many wrong tries from this device", (await app.Accounts.CheckAsync("Yasin Arafat", "M00001", "9.9.9.9")).Error);
        Assert.True((await app.Accounts.CheckAsync("Yasin Arafat", "M00001", "8.8.8.8")).Success);
    }

    [Fact]
    public async Task Two_people_with_the_same_name_must_use_their_ID()
    {
        using var app = new TestApp();
        await app.StaffAsync(("1", "Rahim"), ("2", "Rahim"));

        Assert.StartsWith("More than one person has this name", (await app.Accounts.CheckAsync("Rahim", "M00001", null)).Error);
        Assert.True((await app.Accounts.CheckAsync("M00002", "M00002", null)).Success);
    }

    [Fact]
    public async Task Blocked_and_reset_users()
    {
        using var app = new TestApp();
        await app.StaffAsync(("1", "Yasin Arafat"));
        var yasin = await app.UserIdAsync("M00001");
        var signedIn = (await app.Accounts.CheckAsync("Yasin Arafat", "M00001", null)).User!;
        await app.Accounts.ChangePasswordAsync(yasin, "M00001", "secret-1", "secret-1");

        Assert.Null(await app.Accounts.SetBlockedAsync(yasin, true));
        Assert.Equal("This account is turned off. Please contact the office admin.", (await app.Accounts.CheckAsync("Yasin Arafat", "secret-1", null)).Error);
        Assert.Null(await app.Accounts.FindValidAsync(app.PrincipalOf(signedIn)));
        Assert.Null(await app.Accounts.SetBlockedAsync(yasin, false));

        Assert.Null(await app.Accounts.ResetPasswordAsync(yasin));
        Assert.True((await app.Accounts.CheckAsync("Yasin Arafat", "M00001", null)).User!.MustChangePassword);
    }
}

public class BridgeTests
{
    private static readonly DateTime Day = new(2026, 12, 9);

    [Theory]
    [InlineData("12", "M00012")]
    [InlineData("00012", "M00012")]
    [InlineData("123456", "M123456")]
    [InlineData("a7", "A7")]
    [InlineData("0", null)]
    [InlineData("superadmin", null)]
    [InlineData("", null)]
    public void Machine_numbers_become_IDs(string pin, string? code) => Assert.Equal(code, BridgeService.StaffCode(pin));

    [Fact]
    public void Punches_alternate_in_and_out_ignoring_double_presses()
    {
        var visits = VisitRules.Pair([
            Day.AddHours(9),                                   // in
            Day.AddHours(9).AddSeconds(3),                     // pressed twice: ignored
            Day.AddHours(13),                                  // out
            Day.AddHours(13).AddMinutes(1),                    // pressed again just after: ignored
            Day.AddHours(14),                                  // in
            Day.AddHours(18).AddMinutes(30),                   // out
            Day.AddHours(20)                                   // in, no check-out yet
        ]);
        Assert.Equal([(Day.AddHours(9), (DateTime?)Day.AddHours(13)), (Day.AddHours(14), Day.AddHours(18).AddMinutes(30)), (Day.AddHours(20), null)], visits);
    }

    [Fact]
    public async Task Punches_make_visits_and_late_or_repeated_punches_end_up_right()
    {
        using var app = new TestApp();
        await app.StaffAsync(("1", "Yasin"));

        var first = await app.PunchAsync(("1", Day.AddHours(9)), ("1", Day.AddHours(18)));
        Assert.Equal((2, 2, 0), (first.Received, first.Added, first.AlreadyHad));
        Assert.Equal([(Day.AddHours(9), (DateTime?)Day.AddHours(18))], await app.VisitsAsync("M00001"));

        // The machine resends everything, plus a lunch break it had not sent yet (older punches arrive late).
        var second = await app.PunchAsync(("1", Day.AddHours(9)), ("1", Day.AddHours(13)), ("1", Day.AddHours(14)), ("1", Day.AddHours(18)));
        Assert.Equal((2, 2), (second.Added, second.AlreadyHad));
        Assert.Equal([(Day.AddHours(9), (DateTime?)Day.AddHours(13)), (Day.AddHours(14), Day.AddHours(18))], await app.VisitsAsync("M00001"));
    }

    [Fact]
    public async Task A_punch_from_an_unknown_number_makes_a_user_named_later()
    {
        using var app = new TestApp();
        var result = await app.PunchAsync(("7", Day.AddHours(9)), ("bad pin that is far too long", Day));
        Assert.Equal((1, 1), (result.Added, result.NewUsers));
        Assert.Equal("User M00007", (await app.Accounts.FindAsync(await app.UserIdAsync("M00007")))!.Name);

        var named = await app.StaffAsync(("7", "Kamrul Karim"), ("8", ""));
        Assert.Equal((1, 1), (named.Added, named.Renamed));
        Assert.Equal("Kamrul Karim", (await app.Accounts.FindAsync(await app.UserIdAsync("M00007")))!.Name);
        Assert.Equal("User M00008", (await app.Accounts.FindAsync(await app.UserIdAsync("M00008")))!.Name);
    }

    [Fact]
    public async Task Requests_wait_for_the_bridge_and_are_handed_over_once()
    {
        using var app = new TestApp();
        var status = new BridgeStatus("1.0.0", "NYU7252800300", app.Settings.Now, 0, null);

        (bool, DateTime?, DateTime?) nothing = (false, null, null);
        async Task<(bool, DateTime?, DateTime?)> AskedAsync()
        {
            var asked = await app.Bridge.StatusAsync(status, "1.2.3.4");
            return (asked.GetUsers, asked.PunchesFrom, asked.PunchesTo);
        }

        Assert.Equal(nothing, await AskedAsync());
        Assert.Null(await app.Bridge.RequestAsync(true, null, null));
        Assert.Null(await app.Bridge.RequestAsync(false, Day.AddDays(-30), Day));
        Assert.Equal("The To date cannot be after today.", await app.Bridge.RequestAsync(false, Day, Day.AddDays(5)));

        Assert.Equal((true, (DateTime?)Day.AddDays(-30), (DateTime?)Day), await AskedAsync());
        Assert.Equal(nothing, await AskedAsync());
        Assert.Equal("NYU7252800300", (await app.Bridge.GetStateAsync())!.Status.MachineSerial);

        // The bridge PC may be on another clock: the machine's last contact comes in UTC and is kept in office time.
        await app.Bridge.StatusAsync(status with { MachineLastContact = new DateTime(2026, 12, 10, 3, 59, 0, DateTimeKind.Utc) }, "1.2.3.4");
        Assert.Equal(new DateTime(2026, 12, 10, 9, 59, 0), (await app.Bridge.GetStateAsync())!.Status.MachineLastContact);
        Assert.Null(BridgeHealth.Problem(await app.Bridge.GetStateAsync(), app.Settings.Now));

        app.Clock.Now = app.Clock.Now.AddMinutes(10);
        Assert.StartsWith("The Attendance Bridge last reported", BridgeHealth.Problem(await app.Bridge.GetStateAsync(), app.Settings.Now));
        Assert.StartsWith("The Attendance Bridge has not connected", BridgeHealth.Problem(null, app.Settings.Now));
    }

    [Fact]
    public async Task Blocking_on_the_machine_goes_to_the_bridge_and_its_reports_show_on_People()
    {
        using var app = new TestApp();
        await app.StaffAsync(("8", "Nasim"), ("9", "Rony"));
        var (nasim, rony) = (await app.UserIdAsync("M00008"), await app.UserIdAsync("M00009"));
        var status = new BridgeStatus("1.1.0", "NYU7252800300", app.Settings.Now, 0, null, []);
        Task<BridgeRequests> ReportAsync(params BridgeBlock[] blocks) => app.Bridge.StatusAsync(status with { Blocks = [.. blocks] }, "1.2.3.4");

        // Needs a bridge that knows how: one that has not connected, or an older one, cannot block anyone.
        Assert.StartsWith("The Attendance Bridge has not connected", await app.Bridge.SetMachineBlockedAsync(nasim, true));
        await app.Bridge.StatusAsync(status with { Version = "1.0.0", Blocks = null }, "1.2.3.4");
        Assert.StartsWith("The Attendance Bridge on the office PC is version 1.0.0", await app.Bridge.SetMachineBlockedAsync(nasim, true));
        Assert.Empty((await ReportAsync()).Blocked!);
        Assert.Equal("User not found.", await app.Bridge.SetMachineBlockedAsync(9999, true));

        // Asked: the bridge gets the whole list with every report, and People shows it as on the way.
        Assert.Null(await app.Bridge.SetMachineBlockedAsync(nasim, true));
        Assert.Null(await app.Bridge.SetMachineBlockedAsync(nasim, true));
        var waiting = Assert.Single(await app.Bridge.GetMachineBlocksAsync());
        Assert.Equal((nasim, true, (string?)null), (waiting.Key, waiting.Value.InProgress, waiting.Value.State));
        Assert.Equal(["8"], (await ReportAsync()).Blocked);
        Assert.Equal(["8"], (await ReportAsync(new BridgeBlock("8", MachineBlockStates.Saving, 0, null))).Blocked);
        Assert.True((await app.Bridge.GetMachineBlocksAsync())[nasim].InProgress);

        await ReportAsync(new BridgeBlock("8", MachineBlockStates.Blocked, 2, null));
        var blocked = (await app.Bridge.GetMachineBlocksAsync())[nasim];
        Assert.True(blocked is { IsBlocked: true, InProgress: false, Saved: 2 });

        // A block the bridge could not do: shown with its reason, and "Try again" reaches the bridge.
        Assert.Null(await app.Bridge.SetMachineBlockedAsync(rony, true));
        await ReportAsync(new BridgeBlock("8", MachineBlockStates.Blocked, 2, null), new BridgeBlock("9", MachineBlockStates.Failed, 0, "The machine did not send…"));
        Assert.True((await app.Bridge.GetMachineBlocksAsync())[rony] is { IsFailed: true, Error: "The machine did not send…" });
        Assert.Null((await ReportAsync()).BlocksRetry);
        await app.Bridge.RetryMachineBlocksAsync();
        Assert.NotNull((await ReportAsync()).BlocksRetry);
        Assert.Null(await app.Bridge.SetMachineBlockedAsync(rony, false));

        // Unblocked: off the list at once; still shown until the bridge has put them back.
        Assert.Null(await app.Bridge.SetMachineBlockedAsync(nasim, false));
        Assert.Empty((await ReportAsync(new BridgeBlock("8", MachineBlockStates.Blocked, 2, null))).Blocked!);
        Assert.True((await app.Bridge.GetMachineBlocksAsync())[nasim] is { Wanted: false, InProgress: true });
        await ReportAsync(new BridgeBlock("8", MachineBlockStates.UnblockFailed, 2, "The machine refused 1 of the 3 records put back (code -1002)."));
        Assert.True((await app.Bridge.GetMachineBlocksAsync())[nasim].IsFailed);
        await ReportAsync();
        Assert.Empty(await app.Bridge.GetMachineBlocksAsync());
    }

    [Fact]
    public async Task A_staff_member_sees_the_people_chosen_for_them()
    {
        using var app = new TestApp();
        await app.StaffAsync(("1", "Yasin"), ("2", "Sujon"), ("3", "Mitu"));
        await app.PunchAsync(("1", Day.AddHours(9)), ("2", Day.AddHours(10)), ("3", Day.AddHours(11)));
        var (yasin, sujon, mitu) = (await app.UserIdAsync("M00001"), await app.UserIdAsync("M00002"), await app.UserIdAsync("M00003"));
        var staff = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, yasin.ToString()), new Claim(ClaimTypes.Role, Roles.Staff)], "test"));
        Task<List<MemberDay>> ReportAsync(int? member = null) => app.Reports.GetDailyReportAsync(app.Reports.ViewerFor(staff), Day, Day, member);

        // Yasin may see Sujon (and himself), not Mitu. Himself and unknown people in the list are ignored.
        Assert.Null(await app.Access.SaveAsync(yasin, false, [sujon, yasin, 9999]));
        Assert.Equal([sujon], app.Access.For(yasin).People);
        Assert.Equal([yasin, sujon], (await ReportAsync()).Select(d => d.UserId));
        Assert.Equal(sujon, Assert.Single(await ReportAsync(sujon)).UserId);
        Assert.Equal(yasin, Assert.Single(await ReportAsync(mitu)).UserId); // not allowed: his own
        Assert.Equal(2, (await app.Reports.GetMemberChoicesAsync(app.Reports.ViewerFor(staff))).Count);
        Assert.Equal(2, (await app.Reports.GetVisitsAsync(app.Reports.ViewerFor(staff), Day, Day)).Count);

        // Kept after a restart.
        var restarted = new AccessService(app);
        await restarted.LoadAsync();
        Assert.Equal([sujon], restarted.For(yasin).People);

        // Everyone, then back to only his own.
        Assert.Null(await app.Access.SaveAsync(yasin, true, []));
        Assert.Equal(3, (await ReportAsync()).Count);
        Assert.Null(await app.Access.SaveAsync(yasin, false, []));
        Assert.Equal(yasin, Assert.Single(await ReportAsync()).UserId);
        Assert.Empty(app.Access.All);
        using var db = app.CreateDbContext();
        Assert.False(db.Settings.Any(s => s.Key.StartsWith("Access:")));

        Assert.NotNull(await app.Access.SaveAsync(9999, true, [])); // not a staff member
    }

    [Fact]
    public async Task Late_entry_and_early_leave_follow_each_persons_working_time()
    {
        using var app = new TestApp(); // "now" is 10 Dec 10:00, the day after Day
        await app.StaffAsync(("1", "Yasin"), ("2", "Sujon"), ("3", "Mitu"));
        var (yasin, sujon, mitu) = (await app.UserIdAsync("M00001"), await app.UserIdAsync("M00002"), await app.UserIdAsync("M00003"));
        var (yesterday, today) = (Day, Day.AddDays(1));
        await app.PunchAsync(
            ("1", yesterday.AddHours(8).AddMinutes(20)), ("1", yesterday.AddHours(16).AddMinutes(5)),   // 8-4: 20 min late
            ("2", yesterday.AddHours(8).AddMinutes(50)), ("2", yesterday.AddHours(15).AddMinutes(30)),  // 9-4: on time in, 30 min early
            ("3", yesterday.AddHours(12).AddMinutes(10)), ("3", yesterday.AddHours(16)),                // half day 12-4: 10 min late
            ("1", today.AddHours(8)), ("1", today.AddHours(9).AddMinutes(30)),                              // today, went out at 9:30
            ("2", today.AddHours(9).AddMinutes(40)));                                                     // today, late, still inside
        var admin = new Viewer(0, true, true);

        Assert.Equal("08:00-16:00", app.Schedule.UsualFor(sujon, today).Key); // until chosen: the first full day
        Assert.Null(await app.Schedule.SetUsualAsync([sujon], "09:00-16:00", yesterday));
        Assert.NotNull(await app.Schedule.SetUsualAsync([sujon], "12:00-16:00", yesterday)); // a half day is not a usual time
        Assert.NotNull(await app.Schedule.SetUsualAsync([], "09:00-16:00", yesterday));
        Assert.Null(await app.Schedule.SetHalfDayAsync([mitu], yesterday, "12:00-16:00"));
        Assert.NotNull(await app.Schedule.SetHalfDayAsync([mitu], yesterday, "08:00-16:00"));

        var days = await app.Reports.GetPunctualityAsync(admin, yesterday, today);
        DayPunctuality Of(int user, DateTime day) => days.Single(d => d.Day.UserId == user && d.Day.Day == day);
        Assert.Equal((TimeSpan.FromMinutes(20), TimeSpan.Zero), (Of(yasin, yesterday).Late, Of(yasin, yesterday).Early));
        Assert.Equal((TimeSpan.Zero, TimeSpan.FromMinutes(30)), (Of(sujon, yesterday).Late, Of(sujon, yesterday).Early));
        Assert.Equal((TimeSpan.FromMinutes(10), TimeSpan.Zero, true), (Of(mitu, yesterday).Late, Of(mitu, yesterday).Early, Of(mitu, yesterday).Time.HalfDay));
        Assert.Equal((TimeSpan.Zero, (TimeSpan?)null), (Of(yasin, today).Late, Of(yasin, today).Early));   // may still come back today
        Assert.Equal((TimeSpan.FromMinutes(40), (TimeSpan?)null), (Of(sujon, today).Late, Of(sujon, today).Early));
        Assert.True(Of(yasin, yesterday).IsLate && !Of(yasin, yesterday).OnTime && !Of(sujon, yesterday).IsLate && Of(sujon, yesterday).LeftEarly);

        var summary = ReportService.SummarizePunctuality(days).Single(s => s.UserId == sujon);
        Assert.Equal((2, 1, TimeSpan.FromMinutes(40), 1, TimeSpan.FromMinutes(30), 0), (summary.Days, summary.LateDays, summary.LateTotal, summary.EarlyDays, summary.EarlyTotal, summary.OnTimeDays));

        // 20 minutes allowed: Yasin and Mitu were on time yesterday; Sujon still left 30 minutes early.
        Assert.Null(await app.Schedule.SaveSettingsAsync(app.Schedule.Current with { GraceMinutes = 20 }));
        days = await app.Reports.GetPunctualityAsync(admin, yesterday, yesterday);
        Assert.True(Of(yasin, yesterday).OnTime && Of(mitu, yesterday).OnTime && Of(sujon, yesterday).LeftEarly);

        // Kept after a restart; removing the half day gives the usual time back.
        var restarted = new ScheduleService(app);
        await restarted.LoadAsync();
        Assert.Equal(("09:00-16:00", 20, true), (restarted.UsualFor(sujon, today).Key, restarted.Current.GraceMinutes, restarted.Current.StaffSetOwn));
        Assert.Equal((mitu, yesterday, "12:00-16:00"), Assert.Single(await restarted.GetHalfDaysAsync(yesterday, today)) is var h ? (h.UserId, h.Day, h.Time.Key) : default);
        Assert.Null(await app.Schedule.SetHalfDayAsync([mitu], yesterday, null));
        Assert.Empty(await app.Schedule.GetHalfDaysAsync(yesterday, today));

        // A new usual time counts from its day on: yesterday is still judged by the time Yasin had then (8-4, 20 min late).
        Assert.Null(await app.Schedule.SaveSettingsAsync(app.Schedule.Current with { GraceMinutes = 0 }));
        Assert.Null(await app.Schedule.SetUsualAsync([yasin], "09:00-16:00", today));
        Assert.Equal(("08:00-16:00", "09:00-16:00"), (app.Schedule.UsualFor(yasin, yesterday).Key, app.Schedule.UsualFor(yasin, today).Key));
        days = await app.Reports.GetPunctualityAsync(admin, yesterday, today);
        Assert.Equal((TimeSpan.FromMinutes(20), "08:00-16:00"), (Of(yasin, yesterday).Late, Of(yasin, yesterday).Time.Key));
        Assert.Equal("09:00-16:00", Of(yasin, today).Time.Key);
        // Sujon: 9-4 since yesterday, back to 8-4 from tomorrow; setting it again from today replaces the planned change.
        Assert.Null(await app.Schedule.SetUsualAsync([sujon], "08:00-16:00", today.AddDays(1)));
        Assert.Equal(("09:00-16:00", "08:00-16:00"), (app.Schedule.UsualFor(sujon, today).Key, app.Schedule.UsualFor(sujon, today.AddDays(1)).Key));
        Assert.Null(await app.Schedule.SetUsualAsync([sujon], "09:00-16:00", today));
        Assert.Equal([yesterday], app.Schedule.UsualChanges(sujon).Select(c => c.From)); // same hours as before: no new entry
        restarted = new ScheduleService(app);
        await restarted.LoadAsync();
        Assert.Equal([today], restarted.UsualChanges(yasin).Select(c => c.From));
        Assert.Equal("08:00-16:00", restarted.UsualFor(yasin, yesterday).Key);

        // Left out of Late / early: their days are not in the report; kept after a restart; and back in.
        Assert.Null(await app.Schedule.SetExemptAsync([sujon, mitu], true));
        Assert.All(await app.Reports.GetPunctualityAsync(admin, yesterday, today), d => Assert.Equal(yasin, d.Day.UserId));
        restarted = new ScheduleService(app);
        await restarted.LoadAsync();
        Assert.True(restarted.IsExempt(sujon) && restarted.IsExempt(mitu) && !restarted.IsExempt(yasin));
        Assert.Null(await app.Schedule.SetExemptAsync([sujon], false));
        Assert.True(!app.Schedule.IsExempt(sujon) && app.Schedule.IsExempt(mitu));
        Assert.Contains(await app.Reports.GetPunctualityAsync(admin, yesterday, today), d => d.Day.UserId == sujon);

        // The list: needs a full day; times are kept in order without doubles.
        Assert.NotNull(await app.Schedule.SaveSettingsAsync(app.Schedule.Current with { Times = [new(new(8, 0), new(12, 0), true)] }));
        Assert.Null(await app.Schedule.SaveSettingsAsync(app.Schedule.Current with { Times = [new(new(10, 0), new(18, 0)), new(new(8, 0), new(16, 0)), new(new(8, 0), new(16, 0))] }));
        Assert.Equal(["08:00-16:00", "10:00-18:00"], app.Schedule.Current.Times.Select(t => t.Key));
    }

    [Fact]
    public async Task Absent_days_are_working_days_without_a_visit()
    {
        using var app = new TestApp(); // "now" is Thursday 10 Dec 10:00; staff are added "now"
        await app.StaffAsync(("1", "Yasin"), ("2", "Sujon"), ("3", "Mitu"));
        var (yasin, sujon, mitu) = (await app.UserIdAsync("M00001"), await app.UserIdAsync("M00002"), await app.UserIdAsync("M00003"));
        DateTime Dec(int day) => new(2026, 12, day);
        await app.PunchAsync(
            ("1", Dec(4).AddHours(10)),                                                       // Friday: a weekly day off
            ("1", Dec(5).AddHours(8)), ("1", Dec(7).AddHours(8)), ("1", Dec(8).AddHours(8)),  // Yasin missed Sunday the 6th
            ("1", Dec(9).AddHours(8)), ("1", Dec(10).AddHours(8)),
            ("2", Dec(9).AddHours(8)));                                                       // Sujon came on the 9th, not yet today
        var admin = new Viewer(0, true, true);
        async Task<AbsenceReport> ReportAsync(Viewer? viewer = null) => await app.Reports.GetAbsenceAsync(viewer ?? admin, Dec(1), Dec(31));
        static (int, int, int, bool) Of(AbsenceReport report, int user) =>
            report.People.Single(p => p.UserId == user) is var p ? (p.WorkingDays, p.Present, p.Absent, p.NotYet) : default;

        // Friday is off until chosen. People count from the day they first came (or were added); days to come do not count.
        var report = await ReportAsync();
        Assert.Equal(9, report.WorkingDays); // 1-10 Dec without Friday the 4th
        Assert.Equal((6, 5, 1, false), Of(report, yasin));
        Assert.Equal((1, 1, 0, true), Of(report, sujon));  // today is not over: not in yet, not absent
        Assert.Equal((0, 0, 0, true), Of(report, mitu));   // added today
        Assert.Equal([(yasin, Dec(6), false), (sujon, Dec(10), true), (mitu, Dec(10), true)], report.Days.Select(d => (d.UserId, d.Day, d.NotYet)));
        Assert.Equal((1, 6, 86), (report.Absent, report.Present, report.Percent));

        // A holiday is not a working day; removing it makes it one again.
        Assert.NotNull(await app.Holidays.AddHolidayAsync(Dec(6), Dec(6), " "));
        Assert.NotNull(await app.Holidays.AddHolidayAsync(Dec(6), Dec(5), "Backwards"));
        Assert.Null(await app.Holidays.AddHolidayAsync(Dec(6), Dec(6), "Founders' day"));
        report = await ReportAsync();
        Assert.Equal((8, "Founders' day"), (report.WorkingDays, report.Holidays.Single().Name));
        Assert.Equal((5, 5, 0, false), Of(report, yasin));
        Assert.Equal("Founders' day", app.Holidays.DayOff(Dec(6)));
        var restarted = new HolidayService(app);
        await restarted.LoadAsync();
        Assert.Equal("Founders' day", restarted.HolidayName(Dec(6)));
        await app.Holidays.RemoveHolidayAsync(Dec(6));
        Assert.Equal((6, 5, 1, false), Of(await ReportAsync(), yasin));

        // Visits on a day off are not judged late or early.
        Assert.Empty(await app.Reports.GetPunctualityAsync(admin, Dec(4), Dec(4)));
        Assert.Single(await app.Reports.GetPunctualityAsync(admin, Dec(5), Dec(5)));

        // Friday and Saturday off: Yasin's Saturday no longer counts. The week keeps a working day.
        Assert.NotNull(await app.Holidays.SaveOffDaysAsync(Enum.GetValues<DayOfWeek>()));
        Assert.Null(await app.Holidays.SaveOffDaysAsync([DayOfWeek.Friday, DayOfWeek.Saturday]));
        Assert.Equal((5, 4, 1, false), Of(await ReportAsync(), yasin));
        Assert.Equal("Friday and Saturday", app.Holidays.OffDaysText);
        Assert.Empty(await app.Reports.GetPunctualityAsync(admin, Dec(5), Dec(5)));
        await restarted.LoadAsync();
        Assert.True(restarted.OffDays.SetEquals([DayOfWeek.Friday, DayOfWeek.Saturday]));

        // After the working time is over, not having come today is absent.
        app.Clock.Now = new DateTimeOffset(2026, 12, 10, 11, 0, 0, TimeSpan.Zero); // 17:00 in Dhaka
        report = await ReportAsync();
        Assert.Equal((2, 1, 1, false), Of(report, sujon));
        Assert.Equal((1, 0, 1, false), Of(report, mitu));

        // Someone blocked is expected only up to the last day they came; someone left out is not listed.
        Assert.Null(await app.Accounts.SetBlockedAsync(sujon, true));
        await app.Holidays.SaveLeftOutAsync([mitu, 9999]);
        report = await ReportAsync();
        Assert.Equal((1, 1, 0, false), Of(report, sujon));
        Assert.DoesNotContain(report.People, p => p.UserId == mitu);
        await restarted.LoadAsync();
        Assert.True(restarted.IsLeftOut(mitu) && !restarted.IsLeftOut(9999));

        // A staff member sees their own absent days only.
        var own = await ReportAsync(new Viewer(yasin, false, false));
        Assert.Equal(yasin, own.People.Single().UserId);
        Assert.NotEmpty(AbsenceExcel.Build(report, Dec(1), Dec(31), "Office", null, app.Holidays.OffDaysText));
    }

    [Fact]
    public async Task People_hidden_from_reports_are_in_none_of_them_until_put_back()
    {
        using var app = new TestApp(); // "now" is 10 Dec 10:00, the day after Day
        await app.StaffAsync(("1", "Yasin"), ("2", "Sujon"));
        var (yasin, sujon) = (await app.UserIdAsync("M00001"), await app.UserIdAsync("M00002"));
        await app.PunchAsync(("1", Day.AddHours(9)), ("1", Day.AddHours(15)), ("2", Day.AddHours(9)), ("2", Day.AddHours(15)),
            ("1", Day.AddDays(1).AddHours(8)));
        app.Clock.Now = new DateTimeOffset(2026, 12, 12, 11, 0, 0, TimeSpan.Zero); // Saturday 17:00: both absent today

        async Task<int[]> CountsAsync(Viewer viewer, int user, int? member = null)
        {
            var (from, to) = (Day, Day.AddDays(3));
            return
            [
                (await app.Reports.GetVisitsAsync(viewer, from, to, member)).Count(v => v.UserId == user),
                (await app.Reports.GetDailyReportAsync(viewer, from, to, member)).Count(d => d.UserId == user),
                (await app.Reports.GetPunctualityAsync(viewer, from, to, member)).Count(d => d.Day.UserId == user),
                (await app.Reports.GetAbsenceAsync(viewer, from, to, member)).People.Count(p => p.UserId == user),
                (await app.Reports.GetMemberChoicesAsync(viewer)).Count(m => m.UserId == user)
            ];
        }
        var admin = new Viewer(0, true, true);
        var himself = new Viewer(yasin, false, false);
        int[] before = [2, 2, 2, 1, 1], none = [0, 0, 0, 0, 0], others = [1, 1, 1, 1, 1], after = [3, 3, 3, 1, 1];
        Assert.Equal(before, await CountsAsync(admin, yasin));

        Assert.NotNull(await app.Access.SetHiddenAsync(9999, true));
        Assert.Null(await app.Access.SetHiddenAsync(yasin, true));
        Assert.Equal(none, await CountsAsync(admin, yasin));
        Assert.Equal(none, await CountsAsync(admin, yasin, yasin));       // also when asked for by name
        Assert.Equal(none, await CountsAsync(himself, yasin));
        Assert.Equal(others, await CountsAsync(admin, sujon));   // the others are unchanged

        // Punches still arrive, the choice survives a restart, and putting them back shows everything.
        await app.PunchAsync(("1", Day.AddDays(3).AddHours(8)));
        var restarted = new AccessService(app);
        await restarted.LoadAsync();
        Assert.True(restarted.IsHidden(yasin) && !restarted.IsHidden(sujon));
        Assert.Null(await app.Access.SetHiddenAsync(yasin, false));
        Assert.Equal(after, await CountsAsync(admin, yasin));
    }

    [Fact]
    public async Task A_day_of_leave_is_neither_absent_nor_present()
    {
        using var app = new TestApp(); // "now" is Thursday 10 Dec 10:00
        await app.StaffAsync(("1", "Yasin"), ("2", "Sujon"));
        var (yasin, sujon) = (await app.UserIdAsync("M00001"), await app.UserIdAsync("M00002"));
        DateTime Dec(int day) => new(2026, 12, day);
        await app.PunchAsync(("1", Dec(6).AddHours(8)), ("1", Dec(8).AddHours(8)), ("1", Dec(8).AddHours(16)),   // Yasin: not on the 7th and 9th
            ("2", Dec(6).AddHours(8)), ("2", Dec(7).AddHours(8)), ("2", Dec(8).AddHours(8)), ("2", Dec(9).AddHours(8)));
        var admin = new Viewer(0, true, true);
        async Task<(int Working, int Present, int Absent)> AbsenceAsync(int user) =>
            (await app.Reports.GetAbsenceAsync(admin, Dec(6), Dec(9))).People.Single(p => p.UserId == user) is var p ? (p.WorkingDays, p.Present, p.Absent) : default;
        async Task<int> VisitsAsync(int user) => (await app.Reports.GetVisitsAsync(admin, Dec(6), Dec(9))).Count(v => v.UserId == user);

        Assert.Equal((4, 2, 2), await AbsenceAsync(yasin));
        Assert.Equal(2, await VisitsAsync(yasin));

        Assert.NotNull(await app.Leave.AddAsync(yasin, Dec(7), Dec(7), "Holiday in the sun")); // not a kind of the list
        Assert.NotNull(await app.Leave.AddAsync(yasin, Dec(9), Dec(7), "Sick leave"));
        Assert.NotNull(await app.Leave.AddAsync(9999, Dec(7), Dec(7), "Sick leave"));
        Assert.Null(await app.Leave.AddAsync(yasin, Dec(7), Dec(8), "Sick leave"));  // the 8th he came all the same
        Assert.Null(await app.Leave.AddAsync(yasin, Dec(9), Dec(9), "Casual leave"));

        // Leave days are not working days for him: not absent, and the visit of the 8th is in no report.
        Assert.Equal((1, 1, 0), await AbsenceAsync(yasin));
        Assert.Equal(1, await VisitsAsync(yasin));
        Assert.DoesNotContain(await app.Reports.GetDailyReportAsync(admin, Dec(6), Dec(9)), d => d.UserId == yasin && d.Day == Dec(8));
        Assert.DoesNotContain(await app.Reports.GetPunctualityAsync(admin, Dec(6), Dec(9)), d => d.Day.UserId == yasin && d.Day.Day == Dec(8));
        Assert.Equal((4, 4, 0), await AbsenceAsync(sujon)); // nobody else changes
        Assert.Equal(4, await VisitsAsync(sujon));

        // Days in a row of one kind are one line; kept after a restart.
        var restarted = new LeaveService(app);
        await restarted.LoadAsync();
        Assert.Equal([(Dec(9), Dec(9), "Casual leave"), (Dec(7), Dec(8), "Sick leave")], restarted.Runs(Dec(1), Dec(31), yasin).Select(r => (r.From, r.To, r.Type)));
        Assert.Equal("Sick leave", restarted.TypeOn(yasin, Dec(8)));
        Assert.Empty(restarted.Runs(Dec(1), Dec(31), sujon));

        // The kinds of leave can change; leave given keeps its kind. Removing leave makes ordinary days again.
        Assert.NotNull(await app.Leave.SaveTypesAsync([]));
        Assert.Null(await app.Leave.SaveTypesAsync(["Casual leave", " Maternity leave ", "casual leave"]));
        Assert.Equal(["Casual leave", "Maternity leave"], app.Leave.Types);
        Assert.Equal("Sick leave", app.Leave.TypeOn(yasin, Dec(7)));
        await app.Leave.RemoveAsync(yasin, Dec(7), Dec(8));
        Assert.Equal((3, 2, 1), await AbsenceAsync(yasin));
        Assert.Equal(2, await VisitsAsync(yasin));
    }

    [Fact]
    public async Task Half_day_leave_leaves_the_other_half_to_work()
    {
        using var app = new TestApp(); // "now" is Thursday 10 Dec 10:00; the working time is 8:00 to 4:00
        await app.StaffAsync(("1", "Yasin"));
        var yasin = await app.UserIdAsync("M00001");
        DateTime Dec(int day) => new(2026, 12, day);
        // Monday the 7th he comes at noon, Tuesday the 8th he leaves at noon, Wednesday the 9th he does not come.
        await app.PunchAsync(("1", Dec(7).AddHours(12)), ("1", Dec(7).AddHours(16)), ("1", Dec(8).AddHours(8)), ("1", Dec(8).AddHours(12)));
        var admin = new Viewer(0, true, true);

        var before = await app.Reports.GetPunctualityAsync(admin, Dec(7), Dec(9));
        Assert.True(before.Single(d => d.Day.Day == Dec(7)).IsLate && before.Single(d => d.Day.Day == Dec(8)).LeftEarly);

        Assert.NotNull(await app.Leave.AddAsync(yasin, Dec(7), Dec(8), "Sick leave", LeavePart.First)); // half is for one day
        Assert.NotNull(await app.Leave.AddAsync(yasin, Dec(7), Dec(7), "Sick leave", 3));
        Assert.Null(await app.Leave.AddAsync(yasin, Dec(7), Dec(7), "Sick leave", LeavePart.First));
        Assert.Null(await app.Leave.AddAsync(yasin, Dec(8), Dec(8), "Sick leave", LeavePart.Second));
        Assert.Null(await app.Leave.AddAsync(yasin, Dec(9), Dec(9), "Casual leave", LeavePart.First));

        // He is judged against the half he works, and his visits stay in the reports.
        var judged = await app.Reports.GetPunctualityAsync(admin, Dec(7), Dec(9));
        Assert.Equal(2, judged.Count);
        Assert.All(judged, d => Assert.True(d.OnTime));
        Assert.Equal("12:00-16:00", judged.Single(d => d.Day.Day == Dec(7)).Time.Key);
        Assert.Equal("08:00-12:00", judged.Single(d => d.Day.Day == Dec(8)).Time.Key);
        Assert.False(app.Leave.IsOnLeave(yasin, Dec(7)));

        // Not coming for the other half is absent.
        var absence = (await app.Reports.GetAbsenceAsync(admin, Dec(7), Dec(9))).People.Single();
        Assert.Equal((3, 2, 1), (absence.WorkingDays, absence.Present, absence.Absent));

        // 9:00 to 4:00 has the office's 9:00 to 1:00 half day; without one the working time is cut in the middle.
        var halves = app.Schedule.Current.HalfDays;
        Assert.Equal("13:00-16:00", LeavePart.Work(WorkTime.Parse("09:00-16:00")!, LeavePart.First, halves).Key);
        Assert.Equal("10:00-14:00", LeavePart.Work(WorkTime.Parse("10:00-18:00")!, LeavePart.Second, halves).Key);

        var restarted = new LeaveService(app);
        await restarted.LoadAsync();
        var runs = restarted.Runs(Dec(1), Dec(31), yasin);
        Assert.Equal(3, runs.Count);
        Assert.Equal(1.5, runs.Sum(r => r.Days));
        Assert.Equal(LeavePart.Second, restarted.HalfOn(yasin, Dec(8)));
        Assert.Equal("Sick leave", restarted.TypeOn(yasin, Dec(8)));

        // A request for half a day becomes half a day of leave.
        var now = app.Settings.Now;
        Assert.NotNull(await app.Leave.RequestAsync(yasin, Dec(14), Dec(15), "Sick leave", null, now, LeavePart.Second));
        Assert.Null(await app.Leave.RequestAsync(yasin, Dec(14), Dec(14), "Sick leave", null, now, LeavePart.Second));
        Assert.Equal(0.5, app.Leave.Waiting.Single().Days);
        Assert.Null(await app.Leave.DecideAsync(app.Leave.Waiting.Single().Id, true, "Super admin", null, now));
        Assert.Equal(LeavePart.Second, app.Leave.HalfOn(yasin, Dec(14)));
    }

    [Fact]
    public async Task Days_off_and_holidays_inside_a_leave_count_only_when_the_office_says_so()
    {
        using var app = new TestApp(); // Friday is the weekly day off
        DateTime Dec(int day) => new(2026, 12, day);
        Assert.Null(await app.Holidays.AddHolidayAsync(Dec(7), Dec(7), "Test holiday"));

        Assert.False(app.Leave.CountsDaysOff);
        Assert.Equal(8, app.Leave.Count(Dec(1), Dec(10), LeavePart.Whole, app.Holidays)); // without Friday the 4th and the holiday
        Assert.Equal(0.5, app.Leave.Count(Dec(8), Dec(8), LeavePart.First, app.Holidays));
        Assert.Equal(0, app.Leave.Count(Dec(4), Dec(4), LeavePart.First, app.Holidays));

        await app.Leave.SaveCountsDaysOffAsync(true);
        Assert.Equal(10, app.Leave.Count(Dec(1), Dec(10), LeavePart.Whole, app.Holidays));
        Assert.Equal(0.5, app.Leave.Count(Dec(4), Dec(4), LeavePart.First, app.Holidays));

        var restarted = new LeaveService(app);
        await restarted.LoadAsync();
        Assert.True(restarted.CountsDaysOff);
    }

    [Fact]
    public async Task Staff_ask_for_leave_and_an_admin_decides()
    {
        using var app = new TestApp(); // "now" is Thursday 10 Dec 10:00
        await app.StaffAsync(("1", "Yasin"), ("2", "Sujon"));
        var (yasin, sujon) = (await app.UserIdAsync("M00001"), await app.UserIdAsync("M00002"));
        DateTime Dec(int day) => new(2026, 12, day);
        var now = app.Settings.Now;

        Assert.NotNull(await app.Leave.RequestAsync(yasin, Dec(14), Dec(13), "Sick leave", null, now));
        Assert.NotNull(await app.Leave.RequestAsync(yasin, Dec(14), Dec(15), "Nap", null, now));
        Assert.NotNull(await app.Leave.RequestAsync(9999, Dec(14), Dec(15), "Sick leave", null, now));
        Assert.Null(await app.Leave.RequestAsync(yasin, Dec(14), Dec(15), "Sick leave", " fever ", now));
        Assert.NotNull(await app.Leave.RequestAsync(yasin, Dec(15), Dec(16), "Casual leave", null, now)); // overlaps the waiting one
        Assert.Null(await app.Leave.RequestAsync(sujon, Dec(14), Dec(14), "Casual leave", null, now.AddMinutes(1)));
        Assert.Null(await app.Leave.RequestAsync(sujon, Dec(20), Dec(20), "Casual leave", null, now.AddMinutes(2)));
        Assert.Equal(3, app.Leave.Waiting.Count);
        Assert.False(app.Leave.IsOnLeave(yasin, Dec(14))); // nothing counts until approved

        var (first, second, third) = (app.Leave.Waiting[0], app.Leave.Waiting[1], app.Leave.Waiting[2]);
        Assert.Equal((yasin, "fever"), (first.UserId, first.Reason));
        Assert.NotNull(await app.Leave.CancelAsync(first.Id, sujon)); // not his
        Assert.NotNull(await app.Leave.DecideAsync(first.Id, true, "Yasin", null, now, yasin)); // not his own request
        Assert.Null(await app.Leave.DecideAsync(first.Id, true, "Super admin", "get well", now));
        Assert.NotNull(await app.Leave.DecideAsync(first.Id, false, "Super admin", null, now)); // already decided
        Assert.NotNull(await app.Leave.CancelAsync(first.Id, yasin));
        Assert.Null(await app.Leave.DecideAsync(second.Id, false, "Rifat", "too busy", now));
        Assert.Null(await app.Leave.CancelAsync(third.Id, sujon));

        Assert.True(app.Leave.IsOnLeave(yasin, Dec(14)) && app.Leave.IsOnLeave(yasin, Dec(15)));
        Assert.False(app.Leave.IsOnLeave(sujon, Dec(14)) || app.Leave.IsOnLeave(sujon, Dec(20)));
        Assert.Empty(app.Leave.Waiting);

        var restarted = new LeaveService(app);
        await restarted.LoadAsync();
        var kept = restarted.Requests.OrderBy(r => r.Status).Select(r => (r.Status, r.DecidedBy, r.Note)).ToList();
        Assert.Equal(2, kept.Count);
        Assert.Equal((LeaveStatus.Approved, "Super admin", "get well"), kept[0]);
        Assert.Equal((LeaveStatus.Rejected, "Rifat", "too busy"), kept[1]);
        Assert.Equal("Sick leave", restarted.TypeOn(yasin, Dec(15)));
    }

    [Fact]
    public async Task An_admin_is_a_staff_member_who_sees_and_does_everything()
    {
        using var app = new TestApp();
        await app.StaffAsync(("1", "Yasin"), ("2", "Sujon"));
        var (yasin, sujon) = (await app.UserIdAsync("M00001"), await app.UserIdAsync("M00002"));
        var before = app.PrincipalOf((await app.Accounts.FindAsync(yasin))!);
        Assert.NotNull(await app.Accounts.FindValidAsync(before));
        Assert.False(app.Reports.ViewerFor(before).SeesEveryone);

        Assert.NotNull(await app.Access.SetAdminAsync(9999, true));
        Assert.Null(await app.Access.SetAdminAsync(yasin, true));
        Assert.True(app.Access.IsAdmin(yasin) && !app.Access.IsAdmin(sujon));
        Assert.Null(await app.Accounts.FindValidAsync(before)); // signed out: the change counts from the next sign-in

        var user = (await app.Accounts.FindAsync(yasin))!;
        var admin = AccountService.Principal(user, "test", app.Access.IsAdmin(user.Id));
        Assert.True(admin.IsInRole(Roles.Admin) && admin.IsInRole(Roles.Staff) && !admin.IsInRole(Roles.SuperAdmin));
        var viewer = app.Reports.ViewerFor(admin);
        Assert.True(viewer.SeesEveryone && viewer.IsSuperAdmin && viewer.CanSee(sujon));
        Assert.Equal(Roles.Staff, user.Role); // still staff: their attendance is in the reports

        var restarted = new AccessService(app);
        await restarted.LoadAsync();
        Assert.True(restarted.IsAdmin(yasin));
        Assert.Null(await app.Access.SetAdminAsync(yasin, false));
        Assert.False(app.Access.IsAdmin(yasin));
        Assert.Null(await app.Accounts.FindValidAsync(admin));
    }

    [Fact]
    public async Task Staff_see_only_their_own_attendance_unless_allowed()
    {
        using var app = new TestApp();
        await app.StaffAsync(("1", "Yasin"), ("2", "Sujon"));
        await app.PunchAsync(("1", Day.AddHours(9)), ("1", Day.AddHours(11).AddMinutes(30)), ("1", Day.AddHours(14)), ("1", Day.AddHours(15)),
            ("2", Day.AddHours(10)));
        var yasin = await app.UserIdAsync("M00001");
        var sujon = await app.UserIdAsync("M00002");
        var staff = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, yasin.ToString()), new Claim(ClaimTypes.Role, Roles.Staff)], "test"));

        var own = await app.Reports.GetDailyReportAsync(app.Reports.ViewerFor(staff), Day, Day, sujon); // asks for someone else
        var day = Assert.Single(own);
        Assert.Equal((yasin, 2, TimeSpan.FromMinutes(210)), (day.UserId, day.Sessions.Count, day.Total));
        Assert.Single(await app.Reports.GetMemberChoicesAsync(app.Reports.ViewerFor(staff)));

        await app.Settings.SaveAsync(app.Settings.Current with { MembersSeeEveryone = true });
        Assert.Equal(2, (await app.Reports.GetDailyReportAsync(app.Reports.ViewerFor(staff), Day, Day)).Count);

        Assert.Equal("3h 30m", ReportService.FormatDuration(ReportService.Summarize(own).Single().Total));
        Assert.NotEmpty(ReportExcel.Build(own, Day, Day, "Office", "M00001 Yasin"));
    }

    [Fact]
    public async Task The_key_and_the_office_clock()
    {
        using var app = new TestApp();
        Assert.False(await app.Settings.CheckApiKeyAsync("att_anything"));
        var key = await app.Settings.NewApiKeyAsync();
        Assert.True(await app.Settings.CheckApiKeyAsync(key));
        Assert.False(await app.Settings.CheckApiKeyAsync(key + "x"));
        var newer = await app.Settings.NewApiKeyAsync();
        Assert.False(await app.Settings.CheckApiKeyAsync(key));
        Assert.True(await app.Settings.CheckApiKeyAsync(newer));

        Assert.Equal(new DateTime(2026, 12, 10, 10, 0, 0), app.Settings.Now); // 04:00 UTC = 10:00 in Dhaka
        app.Clock.Now = new DateTimeOffset(2026, 12, 10, 20, 0, 0, TimeSpan.Zero);
        Assert.Equal(new DateTime(2026, 12, 11), app.Settings.Today);          // already tomorrow in Dhaka
    }
}
