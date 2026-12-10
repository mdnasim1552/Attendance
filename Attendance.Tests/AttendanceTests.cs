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
        Reports = new ReportService(this, Settings);
    }

    public FixedTime Clock { get; }
    public SettingsService Settings { get; }
    public AccountService Accounts { get; }
    public BridgeService Bridge { get; }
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

        Assert.Equal(new BridgeRequests(false, null, null), await app.Bridge.StatusAsync(status, "1.2.3.4"));
        Assert.Null(await app.Bridge.RequestAsync(true, null, null));
        Assert.Null(await app.Bridge.RequestAsync(false, Day.AddDays(-30), Day));
        Assert.Equal("The To date cannot be after today.", await app.Bridge.RequestAsync(false, Day, Day.AddDays(5)));

        Assert.Equal(new BridgeRequests(true, Day.AddDays(-30), Day), await app.Bridge.StatusAsync(status, "1.2.3.4"));
        Assert.Equal(new BridgeRequests(false, null, null), await app.Bridge.StatusAsync(status, "1.2.3.4"));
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
