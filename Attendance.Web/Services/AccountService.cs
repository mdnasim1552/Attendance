using System.Security.Claims;
using Attendance.Web.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Attendance.Web.Services;

public sealed record SignInCheck(AppUser? User, string? Error)
{
    public bool Success => User is not null;
}

/// <summary>A user as the super admin sees them on Users.</summary>
public sealed record UserRow(int Id, string Login, string? Pin, string Name, string Role, bool IsBlocked, bool MustChangePassword,
    DateTime? LockedUntil, DateTime? LastLoginAt, int Visits, DateTime? LastVisit, DateTime? LastPunch);

/// <summary>
/// Signing in, passwords and the users list.
/// <list type="bullet">
/// <item>Staff sign in with their name (or ID) and, the first time, their ID (like M00012) as the
/// password; then they must choose their own password before seeing anything.</item>
/// <item>Five wrong passwords lock the account for 15 minutes; 20 wrong tries from one address in 15 minutes
/// block that address for a while (guessing names and numbers).</item>
/// </list>
/// </summary>
public class AccountService(IDbContextFactory<AttendanceDbContext> dbFactory, SettingsService settings, IMemoryCache cache)
{
    public const int MaxFailedLogins = 5;
    public static readonly TimeSpan LockTime = TimeSpan.FromMinutes(15);
    public const int MaxFailuresPerAddress = 20;
    public const int MinPasswordLength = 6;

    public const string PasswordClaim = "pwd";
    public const string PasswordSet = "set";
    public const string PasswordMustChange = "change";
    public const string StampClaim = "stamp";

    private const string WrongText = "The name or password is wrong.";

    private static readonly PasswordHasher<AppUser> Hasher = new();

    public async Task<SignInCheck> CheckAsync(string? userName, string? password, string? address)
    {
        userName = userName?.Trim() ?? "";
        password ??= "";
        if (userName.Length == 0 || password.Length == 0)
            return new(null, "Enter your name and password.");
        if (userName.Length > 100 || password.Length > 200)
            return new(null, WrongText);
        if (AddressBlocked(address))
            return new(null, "Too many wrong tries from this device. Please wait 15 minutes and try again.");

        await using var db = await dbFactory.CreateDbContextAsync();
        var login = NormalizeLogin(userName);
        var user = await db.Users.FirstOrDefaultAsync(u => u.Login == login);
        if (user is null)
        {
            var nameKey = NormalizeName(userName);
            var sameName = nameKey.Length == 0 ? [] : await db.Users.Where(u => u.NameKey == nameKey && u.Role == Roles.Staff).Take(2).ToListAsync();
            if (sameName.Count > 1)
                return new(null, "More than one person has this name. Please sign in with your ID (like M00012) instead of your name.");
            user = sameName.SingleOrDefault();
        }
        if (user is null)
        {
            CountAddressFailure(address);
            return new(null, WrongText);
        }

        var now = settings.Now;
        if (user.LockedUntil is DateTime until && until > now)
            return new(null, $"Too many wrong passwords. Try again after {until:h:mm tt}.");

        var check = string.IsNullOrEmpty(user.PasswordHash)
            ? PasswordVerificationResult.Failed
            : Hasher.VerifyHashedPassword(user, user.PasswordHash, password);
        if (check == PasswordVerificationResult.Failed)
        {
            CountAddressFailure(address);
            user.FailedLogins++;
            if (user.FailedLogins >= MaxFailedLogins)
            {
                user.FailedLogins = 0;
                user.LockedUntil = now + LockTime;
            }
            await db.SaveChangesAsync();
            return new(null, user.LockedUntil > now ? $"Too many wrong passwords. Try again after {user.LockedUntil:h:mm tt}." : WrongText);
        }

        if (user.IsBlocked)
            return new(null, "This account is turned off. Please contact the office admin.");

        if (check == PasswordVerificationResult.SuccessRehashNeeded)
            user.PasswordHash = Hasher.HashPassword(user, password);
        user.FailedLogins = 0;
        user.LockedUntil = null;
        user.LastLoginAt = now;
        await db.SaveChangesAsync();
        return new(user, null);
    }

    /// <summary>Changes the user's password. Returns an error to show, or null when done.</summary>
    public async Task<string?> ChangePasswordAsync(int userId, string? current, string? newPassword, string? confirm)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var user = await db.Users.FindAsync(userId);
        if (user is null || user.IsBlocked)
            return "This account is turned off.";
        if (string.IsNullOrEmpty(current) || Hasher.VerifyHashedPassword(user, user.PasswordHash, current) == PasswordVerificationResult.Failed)
            return "The current password is wrong.";
        if (PasswordProblem(user, newPassword, confirm) is { } problem)
            return problem;
        if (Hasher.VerifyHashedPassword(user, user.PasswordHash, newPassword!) != PasswordVerificationResult.Failed)
            return "Choose a password different from the current one.";

        user.PasswordHash = Hasher.HashPassword(user, newPassword!);
        user.MustChangePassword = false;
        user.PasswordChangedAt = settings.Now;
        user.SecurityStamp = Guid.NewGuid().ToString("N");
        user.UpdatedAt = settings.Now;
        await db.SaveChangesAsync();
        return null;
    }

    public static string? PasswordProblem(AppUser user, string? password, string? confirm)
    {
        if (string.IsNullOrEmpty(password) || password.Length < MinPasswordLength)
            return $"The new password must have at least {MinPasswordLength} characters.";
        if (password.Length > 100)
            return "The new password is too long (at most 100 characters).";
        if (password != confirm)
            return "The two new passwords are not the same.";
        if (string.Equals(password.Trim(), user.Login, StringComparison.OrdinalIgnoreCase) ||
            NormalizeName(password) == user.NameKey)
            return "Your password cannot be your ID or your name.";
        return null;
    }

    // ---------- The super admin's users list ----------

    public async Task<List<UserRow>> GetUsersAsync(string? search)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var query = db.Users.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(search))
        {
            var text = search.Trim();
            query = query.Where(u => u.Login.Contains(text) || u.Name.Contains(text));
        }
        return await query.OrderBy(u => u.Role == Roles.SuperAdmin ? 0 : 1).ThenBy(u => u.Login)
            .Select(u => new UserRow(u.Id, u.Login, u.Pin, u.Name, u.Role, u.IsBlocked, u.MustChangePassword, u.LockedUntil,
                u.LastLoginAt,
                db.Visits.Count(v => v.UserId == u.Id),
                db.Visits.Where(v => v.UserId == u.Id).Max(v => (DateTime?)v.CheckIn),
                db.Punches.Where(p => p.UserId == u.Id).Max(p => (DateTime?)p.Time)))
            .ToListAsync();
    }

    /// <summary>A staff member's password goes back to their ID (M00012); they must change it at the next sign-in.</summary>
    public async Task<string?> ResetPasswordAsync(int userId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var user = await db.Users.FindAsync(userId);
        if (user is null)
            return "User not found.";
        if (!user.IsStaff)
            return "The super admin's password is changed on Change password.";
        SetFirstPassword(user);
        user.UpdatedAt = settings.Now;
        await db.SaveChangesAsync();
        return null;
    }

    public async Task<string?> SetBlockedAsync(int userId, bool blocked)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var user = await db.Users.FindAsync(userId);
        if (user is null)
            return "User not found.";
        if (!user.IsStaff)
            return "The super admin cannot be blocked.";
        user.IsBlocked = blocked;
        user.SecurityStamp = Guid.NewGuid().ToString("N");
        user.UpdatedAt = settings.Now;
        await db.SaveChangesAsync();
        return null;
    }

    public async Task UnlockAsync(int userId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        if (await db.Users.FindAsync(userId) is { } user)
        {
            user.LockedUntil = null;
            user.FailedLogins = 0;
            await db.SaveChangesAsync();
        }
    }

    // ---------- Cookies ----------

    /// <summary>The sign-in of a user; <paramref name="admin"/> gives a staff member the admin role too.</summary>
    public static ClaimsPrincipal Principal(AppUser user, string scheme, bool admin = false)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Name, user.Name),
            new(ClaimTypes.Role, user.Role),
            new("login", user.Login),
            new(StampClaim, user.SecurityStamp),
            new(PasswordClaim, user.MustChangePassword ? PasswordMustChange : PasswordSet)
        };
        if (admin && user.IsStaff)
            claims.Add(new Claim(ClaimTypes.Role, Roles.Admin));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, scheme));
    }

    /// <summary>The user behind a cookie, if they may still be signed in (not removed, blocked or reset since).</summary>
    public async Task<AppUser?> FindValidAsync(ClaimsPrincipal principal)
    {
        if (!int.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id))
            return null;
        await using var db = await dbFactory.CreateDbContextAsync();
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id);
        return user is { IsBlocked: false } && user.SecurityStamp == principal.FindFirstValue(StampClaim) ? user : null;
    }

    public async Task<AppUser?> FindAsync(int id)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id);
    }

    // ---------- Helpers ----------

    /// <summary>First password = their ID (M00012); the user must change it.</summary>
    public static void SetFirstPassword(AppUser user)
    {
        user.PasswordHash = Hasher.HashPassword(user, user.Login);
        user.MustChangePassword = true;
        user.FailedLogins = 0;
        user.LockedUntil = null;
        user.SecurityStamp = Guid.NewGuid().ToString("N");
    }

    public static void SetPassword(AppUser user, string password) => user.PasswordHash = Hasher.HashPassword(user, password);

    public static string NormalizeLogin(string login) => login.Trim().ToUpperInvariant();

    /// <summary>Letters and digits only, lower case: "Rifat.Hasan", "rifat hasan" and "RifatHasan" are the same.</summary>
    public static string NormalizeName(string name) =>
        new string(name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private bool AddressBlocked(string? address) =>
        address is not null && cache.TryGetValue(AddressKey(address), out int failures) && failures >= MaxFailuresPerAddress;

    private void CountAddressFailure(string? address)
    {
        if (address is null)
            return;
        var key = AddressKey(address);
        var failures = cache.TryGetValue(key, out int count) ? count + 1 : 1;
        cache.Set(key, failures, LockTime);
    }

    private static string AddressKey(string address) => "login-failures:" + address;
}
