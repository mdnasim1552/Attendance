using System.Security.Cryptography;
using Attendance.Web.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Attendance.Web.Data;

/// <summary>Where the app keeps its files (database, sign-in keys, first password note): App_Data next to the app.</summary>
public sealed record AppPaths(string DataDirectory)
{
    /// <summary>Holds the super admin's first password; deleted once they choose their own.</summary>
    public string FirstLoginFile => Path.Combine(DataDirectory, "FIRST-LOGIN.txt");
}

public static class DatabaseSetup
{
    public const string SuperAdminLogin = "SUPERADMIN";

    /// <summary>
    /// "Database": { "Provider": "SQLite" (default) or "SqlServer", "ConnectionString": … }. A plain SQLite file name
    /// is a file in App_Data.
    /// </summary>
    public static void AddAttendanceDatabase(this IServiceCollection services, IConfiguration config, AppPaths paths)
    {
        var provider = config["Database:Provider"] ?? "SQLite";
        var connection = config["Database:ConnectionString"];
        if (string.Equals(provider, "SqlServer", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(connection))
                throw new InvalidOperationException("Set Database:ConnectionString for SQL Server in appsettings.json.");
            services.AddDbContextFactory<AttendanceDbContext>(o => o.UseSqlServer(connection));
            return;
        }

        var sqlite = new SqliteConnectionStringBuilder(string.IsNullOrWhiteSpace(connection) ? "Data Source=attendance.db" : connection);
        if (!Path.IsPathRooted(sqlite.DataSource))
            sqlite.DataSource = Path.Combine(paths.DataDirectory, sqlite.DataSource);
        services.AddDbContextFactory<AttendanceDbContext>(o => o.UseSqlite(sqlite.ToString()));
    }

    /// <summary>Creates or updates the database, adds the super admin the first time, and loads the settings.</summary>
    public static async Task InitializeAsync(IServiceProvider services, IConfiguration config, ILogger logger)
    {
        var dbFactory = services.GetRequiredService<IDbContextFactory<AttendanceDbContext>>();
        var settings = services.GetRequiredService<SettingsService>();
        var paths = services.GetRequiredService<AppPaths>();
        await using var db = await dbFactory.CreateDbContextAsync();
        if (db.Database.IsSqlite())
            await db.Database.MigrateAsync();
        else
            await db.Database.EnsureCreatedAsync();

        await settings.LoadAsync();
        await services.GetRequiredService<AccessService>().LoadAsync();
        await services.GetRequiredService<ScheduleService>().LoadAsync();
        await services.GetRequiredService<HolidayService>().LoadAsync();
        await services.GetRequiredService<LeaveService>().LoadAsync();
        if (await db.Users.AnyAsync(u => u.Role == Roles.SuperAdmin))
            return;

        // Super admin: password from SuperAdmin:Password, or a random one written to App_Data\FIRST-LOGIN.txt.
        // Either way it must be changed at the first sign-in.
        var configured = config["SuperAdmin:Password"];
        var password = string.IsNullOrWhiteSpace(configured) ? RandomPassword() : configured;
        var now = settings.Now;
        var admin = new AppUser
        {
            Login = SuperAdminLogin, Name = config["SuperAdmin:Name"] is { Length: > 0 } name ? name : "Super admin",
            Role = Roles.SuperAdmin, MustChangePassword = true, CreatedAt = now, UpdatedAt = now
        };
        admin.NameKey = AccountService.NormalizeName(admin.Name);
        AccountService.SetPassword(admin, password);
        db.Users.Add(admin);
        await db.SaveChangesAsync();

        if (string.IsNullOrWhiteSpace(configured))
        {
            await File.WriteAllTextAsync(paths.FirstLoginFile,
                $"Attendance - first sign-in of the super admin{Environment.NewLine}{Environment.NewLine}" +
                $"User name: superadmin{Environment.NewLine}Password:  {password}{Environment.NewLine}{Environment.NewLine}" +
                $"You will be asked to choose a new password. This file is deleted when you do.{Environment.NewLine}");
            logger.LogWarning("Super admin created. Its first password is in {File}", paths.FirstLoginFile);
        }
        else
            logger.LogWarning("Super admin created with the password from SuperAdmin:Password (to be changed at first sign-in).");
    }

    private static string RandomPassword()
    {
        const string chars = "abcdefghjkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        return new string(Enumerable.Range(0, 14).Select(_ => chars[RandomNumberGenerator.GetInt32(chars.Length)]).ToArray());
    }
}
