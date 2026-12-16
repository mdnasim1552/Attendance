using System.Security.Claims;
using Attendance.Web.Components;
using Attendance.Web.Data;
using Attendance.Web.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;

var builder = WebApplication.CreateBuilder(args);
// This PC's own values (passwords, keys): appsettings.Local.json is never committed or published.
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);

var paths = new AppPaths(Path.Combine(builder.Environment.ContentRootPath, "App_Data"));
Directory.CreateDirectory(paths.DataDirectory);
builder.Services.AddSingleton(paths);

builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddAttendanceDatabase(builder.Configuration, paths);

// Keep the sign-in keys on disk, so a restart does not sign everyone out.
builder.Services.AddDataProtection()
    .SetApplicationName("Attendance")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(paths.DataDirectory, "keys")));

builder.Services.AddMemoryCache();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<SettingsService>();
builder.Services.AddSingleton<AccessService>();
builder.Services.AddSingleton<ScheduleService>();
builder.Services.AddSingleton<HolidayService>();
builder.Services.AddSingleton<LeaveService>();
builder.Services.AddSingleton<AccountService>();
builder.Services.AddSingleton<BridgeService>();
builder.Services.AddSingleton<ReportService>();

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/login";
        options.AccessDeniedPath = "/access-denied";
        options.ExpireTimeSpan = TimeSpan.FromDays(14);
        options.SlidingExpiration = true;
        options.Cookie.Name = "Attendance.Auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        // Sign out users who were blocked, or whose password changed or was reset since.
        options.Events.OnValidatePrincipal = async context =>
        {
            var accounts = context.HttpContext.RequestServices.GetRequiredService<AccountService>();
            if (context.Principal is null || await accounts.FindValidAsync(context.Principal) is null)
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            }
        };
    });

// Every page needs a signed-in user who has chosen their own password; Change password only needs sign-in.
builder.Services.AddAuthorizationBuilder()
    .SetDefaultPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser()
        .RequireClaim(AccountService.PasswordClaim, AccountService.PasswordSet).Build())
    .AddPolicy("SignedIn", p => p.RequireAuthenticatedUser());
builder.Services.AddCascadingAuthenticationState();

// Behind IIS / nginx: the visitor's address (for blocking repeated wrong passwords) and https.
builder.Services.Configure<ForwardedHeadersOptions>(o => o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto);

var app = builder.Build();

await DatabaseSetup.InitializeAsync(app.Services, app.Configuration, app.Logger);

app.UseForwardedHeaders();
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapStaticAssets();

// ---- The Attendance Bridge (office PC) sends users and punches here (key from Settings, header X-Api-Key) ----
var bridgeApi = app.MapGroup("/api/bridge").AddEndpointFilter(async (context, next) =>
{
    var http = context.HttpContext;
    var cache = http.RequestServices.GetRequiredService<IMemoryCache>();
    var failuresKey = "api-failures:" + http.Connection.RemoteIpAddress;
    if (cache.TryGetValue(failuresKey, out int failures) && failures >= 20)
        return Results.StatusCode(StatusCodes.Status429TooManyRequests);
    if (!await http.RequestServices.GetRequiredService<SettingsService>().CheckApiKeyAsync(http.Request.Headers["X-Api-Key"]))
    {
        cache.Set(failuresKey, failures + 1, TimeSpan.FromMinutes(15));
        return Results.Json(new { error = "Wrong or missing key. Copy the key from Settings in the Attendance website." }, statusCode: 401);
    }
    try
    {
        return await next(context);
    }
    catch (BridgeException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
}).WithMetadata(new RequestSizeLimitAttribute(30 * 1024 * 1024));

bridgeApi.MapPost("/users", async (HttpContext context, BridgeUsers request, BridgeService bridge) =>
    Results.Ok(await bridge.ReceiveUsersAsync(request, context.Connection.RemoteIpAddress?.ToString())));
bridgeApi.MapPost("/punches", async (HttpContext context, BridgePunches request, BridgeService bridge) =>
    Results.Ok(await bridge.ReceivePunchesAsync(request, context.Connection.RemoteIpAddress?.ToString())));
bridgeApi.MapPost("/status", async (HttpContext context, BridgeStatus request, BridgeService bridge) =>
    Results.Ok(await bridge.StatusAsync(request, context.Connection.RemoteIpAddress?.ToString())));

app.MapPost("/logout", async (HttpContext context, IAntiforgery antiforgery) =>
{
    await antiforgery.ValidateRequestAsync(context);
    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.LocalRedirect("~/login");
});

app.MapGet("/report/export", async (HttpContext context, DateTime from, DateTime to, int? member, ReportService reports, SettingsService settings) =>
{
    var viewer = reports.ViewerFor(context.User);
    var days = await reports.GetDailyReportAsync(viewer, from, to, member);
    var limit = viewer.Limit(member);
    var who = limit is null ? (viewer.SeesEveryone ? null : "The staff you may see")
        : days.FirstOrDefault() is { } d ? $"{d.Code} {d.Name}" : context.User.FindFirstValue(ClaimTypes.Name);
    var code = limit is null ? null : days.FirstOrDefault()?.Code ?? context.User.FindFirstValue("login");
    return Results.File(ReportExcel.Build(days, from, to, settings.Current.OfficeName, who), XlsxWriter.ContentType, ReportExcel.FileName(from, to, code));
}).RequireAuthorization();

app.MapGet("/absent/export", async (HttpContext context, DateTime from, DateTime to, int? member, ReportService reports, SettingsService settings,
    HolidayService holidays) =>
{
    var viewer = reports.ViewerFor(context.User);
    var report = await reports.GetAbsenceAsync(viewer, from, to, member);
    var limit = viewer.Limit(member);
    var who = limit is null ? (viewer.SeesEveryone ? null : "The staff you may see")
        : report.People.FirstOrDefault() is { } p ? $"{p.Code} {p.Name}" : context.User.FindFirstValue(ClaimTypes.Name);
    var code = limit is null ? null : report.People.FirstOrDefault()?.Code ?? context.User.FindFirstValue("login");
    return Results.File(AbsenceExcel.Build(report, from, to, settings.Current.OfficeName, who, holidays.OffDaysText), XlsxWriter.ContentType,
        AbsenceExcel.FileName(from, to, code));
}).RequireAuthorization();

app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

app.Run();

/// <summary>For the tests.</summary>
public partial class Program;
