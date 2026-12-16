using System.Collections.Concurrent;
using Attendance.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace Attendance.Web.Services;

/// <summary>Whose attendance a staff member may see besides their own: everyone's, or the chosen people's.</summary>
public sealed record AccessRule(bool Everyone, IReadOnlySet<int> People)
{
    public static AccessRule OwnOnly { get; } = new(false, new HashSet<int>());

    public bool IsOwnOnly => !Everyone && People.Count == 0;
}

/// <summary>
/// The super admin's "who may see whose attendance" list (People page). Kept in memory and saved in the Settings
/// table, one row per staff member who sees more than their own: key "Access:12", value "*" (everyone) or "3,5,8".
/// Also the people hidden from every report (key "HiddenFromReports", "3,5"): their punches are still recorded, but
/// nobody, themselves included, sees their attendance until they are put back.
/// </summary>
public class AccessService(IDbContextFactory<AttendanceDbContext> dbFactory)
{
    private const string KeyPrefix = "Access:";
    private const string EveryoneValue = "*";
    private const string HiddenKey = "HiddenFromReports";
    private const string AdminsKey = "Admins";

    private readonly ConcurrentDictionary<int, AccessRule> _rules = new();
    private volatile IReadOnlySet<int> _hidden = new HashSet<int>();

    private volatile IReadOnlySet<int> _admins = new HashSet<int>();

    /// <summary>True for a staff member the super admin made an admin (Settings row "Admins": "3,5").</summary>
    public bool IsAdmin(int userId) => _admins.Contains(userId);

    /// <summary>
    /// Makes a staff member an admin, or an ordinary staff member again. They are signed out, so the change counts
    /// from their next sign-in. Returns an error text, or null when saved.
    /// </summary>
    public async Task<string?> SetAdminAsync(int userId, bool admin)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId && u.Role == Roles.Staff);
        if (user is null)
            return "Choose a staff member.";
        var all = new HashSet<int>(_admins);
        if (admin ? !all.Add(userId) : !all.Remove(userId))
            return null;
        var value = string.Join(',', all.Order());
        if (await db.Settings.FindAsync(AdminsKey) is { } row)
            row.Value = value;
        else
            db.Settings.Add(new Setting { Key = AdminsKey, Value = value });
        user.SecurityStamp = Guid.NewGuid().ToString("N");
        await db.SaveChangesAsync();
        _admins = all;
        return null;
    }

    /// <summary>The people hidden from every report, the dashboard and the Attendance page.</summary>
    public IReadOnlySet<int> Hidden => _hidden;

    public bool IsHidden(int userId) => _hidden.Contains(userId);

    /// <summary>Hides a staff member from every report, or puts them back with all their attendance. Returns an error text, or null when saved.</summary>
    public async Task<string?> SetHiddenAsync(int userId, bool hidden)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        if (!await db.Users.AnyAsync(u => u.Id == userId && u.Role == Roles.Staff))
            return "Choose a staff member.";
        var all = new HashSet<int>(_hidden);
        if (hidden)
            all.Add(userId);
        else
            all.Remove(userId);
        var value = string.Join(',', all.Order());
        if (await db.Settings.FindAsync(HiddenKey) is { } row)
            row.Value = value;
        else
            db.Settings.Add(new Setting { Key = HiddenKey, Value = value });
        await db.SaveChangesAsync();
        _hidden = all;
        return null;
    }

    /// <summary>What this user may see besides their own attendance.</summary>
    public AccessRule For(int userId) => _rules.GetValueOrDefault(userId, AccessRule.OwnOnly);

    /// <summary>Everyone who sees more than their own attendance.</summary>
    public IReadOnlyDictionary<int, AccessRule> All => _rules;

    /// <summary>Reads the list into memory (at start-up).</summary>
    public async Task LoadAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var rows = await db.Settings.AsNoTracking().Where(s => s.Key.StartsWith(KeyPrefix)).ToListAsync();
        _rules.Clear();
        foreach (var row in rows)
        {
            if (int.TryParse(row.Key.AsSpan(KeyPrefix.Length), out var userId) && Parse(row.Value) is { IsOwnOnly: false } rule)
                _rules[userId] = rule;
        }
        _admins = Ids(await db.Settings.AsNoTracking().Where(s => s.Key == AdminsKey).Select(s => s.Value).FirstOrDefaultAsync() ?? "");
        _hidden = Ids(await db.Settings.AsNoTracking().Where(s => s.Key == HiddenKey).Select(s => s.Value).FirstOrDefaultAsync() ?? "");
    }

    /// <summary>
    /// Sets what a staff member may see: everyone's attendance, or the chosen people's (none = only their own).
    /// Returns an error text, or null when saved.
    /// </summary>
    public async Task<string?> SaveAsync(int userId, bool everyone, IEnumerable<int> people)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        if (!await db.Users.AnyAsync(u => u.Id == userId && u.Role == Roles.Staff))
            return "Choose a staff member.";

        var wanted = people.Where(id => id != userId).ToHashSet();
        var known = await db.Users.Where(u => u.Role == Roles.Staff && wanted.Contains(u.Id)).Select(u => u.Id).ToListAsync();
        var rule = everyone ? new AccessRule(true, new HashSet<int>()) : new AccessRule(false, known.ToHashSet());

        var key = KeyPrefix + userId;
        var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == key);
        if (rule.IsOwnOnly)
        {
            if (row is not null)
                db.Settings.Remove(row);
        }
        else
        {
            var value = rule.Everyone ? EveryoneValue : string.Join(',', rule.People.Order());
            if (row is null)
                db.Settings.Add(new Setting { Key = key, Value = value });
            else
                row.Value = value;
        }
        await db.SaveChangesAsync();

        if (rule.IsOwnOnly)
            _rules.TryRemove(userId, out _);
        else
            _rules[userId] = rule;
        return null;
    }

    private static AccessRule Parse(string value)
    {
        if (value.Trim() == EveryoneValue)
            return new AccessRule(true, new HashSet<int>());
        return new AccessRule(false, Ids(value));
    }

    private static HashSet<int> Ids(string value) =>
        value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(text => int.TryParse(text, out var id) ? id : 0)
            .Where(id => id > 0)
            .ToHashSet();
}
