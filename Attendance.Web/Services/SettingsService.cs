using System.Security.Cryptography;
using System.Text;
using Attendance.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace Attendance.Web.Services;

/// <summary>What the super admin sets on Settings.</summary>
public sealed record AppSettings(string OfficeName, string TimeZoneId, bool MembersSeeEveryone)
{
    public static AppSettings Default { get; } = new("NEXUS / HDC Dhaka office", "Asia/Dhaka", false);
}

/// <summary>The key the Attendance Bridge uses to send attendance (only its hash is stored).</summary>
public sealed record ApiKeyInfo(bool Exists, string? Hint, DateTime? CreatedAt);

/// <summary>
/// Settings (kept in memory, saved in the Settings table) and the office's clock: the server may run in
/// another time zone (most hosts use UTC), so "now" and "today" always mean the office's own time.
/// </summary>
public class SettingsService(IDbContextFactory<AttendanceDbContext> dbFactory, TimeProvider time)
{
    private const string OfficeNameKey = "OfficeName";
    private const string TimeZoneKey = "TimeZone";
    private const string MembersSeeEveryoneKey = "MembersSeeEveryone";
    private const string ApiKeyHashKey = "ApiKeyHash";
    private const string ApiKeyHintKey = "ApiKeyHint";
    private const string ApiKeyCreatedKey = "ApiKeyCreatedAt";

    private volatile AppSettings _current = AppSettings.Default;
    private volatile TimeZoneInfo _zone = FindZone(AppSettings.Default.TimeZoneId) ?? TimeZoneInfo.Local;

    public AppSettings Current => _current;

    /// <summary>The office's local time now.</summary>
    public DateTime Now => TimeZoneInfo.ConvertTime(time.GetUtcNow(), _zone).DateTime;

    /// <summary>A UTC time as the office's local time.</summary>
    public DateTime ToOfficeTime(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), _zone);

    public DateTime Today => Now.Date;

    /// <summary>Reads the settings into memory (at start-up).</summary>
    public async Task LoadAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var rows = await db.Settings.AsNoTracking().ToDictionaryAsync(s => s.Key, s => s.Value);
        var d = AppSettings.Default;
        Apply(new AppSettings(
            rows.GetValueOrDefault(OfficeNameKey) ?? d.OfficeName,
            rows.GetValueOrDefault(TimeZoneKey) ?? d.TimeZoneId,
            rows.GetValueOrDefault(MembersSeeEveryoneKey) == "true"));
    }

    public async Task<string?> SaveAsync(AppSettings settings)
    {
        var name = settings.OfficeName.Trim();
        if (name.Length is 0 or > 100)
            return "Enter the office's name (at most 100 letters).";
        if (FindZone(settings.TimeZoneId) is null)
            return "Choose a time zone from the list.";
        settings = settings with { OfficeName = name };

        await using var db = await dbFactory.CreateDbContextAsync();
        await SetAsync(db, OfficeNameKey, settings.OfficeName);
        await SetAsync(db, TimeZoneKey, settings.TimeZoneId);
        await SetAsync(db, MembersSeeEveryoneKey, settings.MembersSeeEveryone ? "true" : "false");
        await db.SaveChangesAsync();
        Apply(settings);
        return null;
    }

    // ---------- The Attendance Bridge's key ----------

    /// <summary>Makes a new key, replacing the old one (which stops working at once). Shown only now.</summary>
    public async Task<string> NewApiKeyAsync()
    {
        var key = "att_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(30)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        await using var db = await dbFactory.CreateDbContextAsync();
        await SetAsync(db, ApiKeyHashKey, Hash(key));
        await SetAsync(db, ApiKeyHintKey, key[^4..]);
        await SetAsync(db, ApiKeyCreatedKey, Now.ToString("O"));
        await db.SaveChangesAsync();
        return key;
    }

    public async Task<ApiKeyInfo> GetApiKeyInfoAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var rows = await db.Settings.AsNoTracking()
            .Where(s => s.Key == ApiKeyHashKey || s.Key == ApiKeyHintKey || s.Key == ApiKeyCreatedKey)
            .ToDictionaryAsync(s => s.Key, s => s.Value);
        return new ApiKeyInfo(rows.ContainsKey(ApiKeyHashKey), rows.GetValueOrDefault(ApiKeyHintKey),
            DateTime.TryParse(rows.GetValueOrDefault(ApiKeyCreatedKey), out var at) ? at : null);
    }

    /// <summary>True when <paramref name="key"/> is the current key (compared in constant time).</summary>
    public async Task<bool> CheckApiKeyAsync(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 200)
            return false;
        await using var db = await dbFactory.CreateDbContextAsync();
        var stored = await db.Settings.AsNoTracking().Where(s => s.Key == ApiKeyHashKey).Select(s => s.Value).FirstOrDefaultAsync();
        return stored is not null &&
               CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(stored), Encoding.ASCII.GetBytes(Hash(key.Trim())));
    }

    // ---------- Time zones ----------

    /// <summary>Time zones offered on Settings (IANA names work on Windows and Linux hosts).</summary>
    public static IReadOnlyList<(string Id, string Text)> TimeZones { get; } =
    [
        ("Asia/Dhaka", "Bangladesh (GMT+6)"),
        ("Asia/Kolkata", "India (GMT+5:30)"),
        ("Asia/Karachi", "Pakistan (GMT+5)"),
        ("Asia/Dubai", "UAE (GMT+4)"),
        ("Asia/Riyadh", "Saudi Arabia (GMT+3)"),
        ("Asia/Kuala_Lumpur", "Malaysia (GMT+8)"),
        ("Asia/Singapore", "Singapore (GMT+8)"),
        ("Europe/London", "United Kingdom"),
        ("America/New_York", "US Eastern"),
        ("UTC", "UTC")
    ];

    private void Apply(AppSettings settings)
    {
        _zone = FindZone(settings.TimeZoneId) ?? _zone;
        _current = settings;
    }

    private static TimeZoneInfo? FindZone(string id)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return null;
        }
    }

    private static async Task SetAsync(AttendanceDbContext db, string key, string value)
    {
        var row = await db.Settings.FindAsync(key);
        if (row is null)
            db.Settings.Add(new Setting { Key = key, Value = value });
        else
            row.Value = value;
    }

    private static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}
