namespace Attendance.Web.Data;

public static class Roles
{
    /// <summary>Controls everything: settings, the bridge key, users, and sees everyone's attendance.</summary>
    public const string SuperAdmin = "SuperAdmin";

    /// <summary>
    /// A staff member the super admin made an admin: besides their own attendance they see and do everything the
    /// super admin does, except choosing admins. Not saved as the user's role (they stay staff, with attendance):
    /// it is a second role of the sign-in, from <see cref="Services.AccessService.IsAdmin"/>.
    /// </summary>
    public const string Admin = "Admin";

    /// <summary>For pages and menu items of the super admin and the admins.</summary>
    public const string Admins = SuperAdmin + "," + Admin;

    /// <summary>A staff member: sees their own attendance, plus whoever the super admin lets them see.</summary>
    public const string Staff = "Staff";
}

/// <summary>
/// Someone who can sign in: every user enrolled on the office machine (sent by the Attendance Bridge; user name =
/// their name, first password = their ID like M00012) and the super admin (made at first start).
/// </summary>
public class AppUser
{
    public int Id { get; set; }

    /// <summary>ID like M00012 for staff (machine user 12), "SUPERADMIN" for the super admin. Unique.</summary>
    public string Login { get; set; } = "";

    /// <summary>The user's number on the attendance machine (staff only).</summary>
    public string? Pin { get; set; }

    public string Name { get; set; } = "";

    /// <summary><see cref="Name"/> without spaces, dots or case, so "Rifat.Hasan" and "rifat hasan" both match.</summary>
    public string NameKey { get; set; } = "";

    public string Role { get; set; } = Roles.Staff;

    public string PasswordHash { get; set; } = "";

    /// <summary>True until the user picks their own password (first sign-in, or after a reset).</summary>
    public bool MustChangePassword { get; set; } = true;

    /// <summary>Blocked by the super admin (left the office…): cannot sign in. Their attendance is kept.</summary>
    public bool IsBlocked { get; set; }

    public int FailedLogins { get; set; }
    public DateTime? LockedUntil { get; set; }

    /// <summary>Changes when the password is changed or reset, or the user is blocked: signs out old sessions.</summary>
    public string SecurityStamp { get; set; } = Guid.NewGuid().ToString("N");

    public DateTime? LastLoginAt { get; set; }
    public DateTime? PasswordChangedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public bool IsStaff => Role == Roles.Staff;
}

/// <summary>One finger / face / card punch on the machine, as the bridge sent it. Visits are made from these.</summary>
public class Punch
{
    public long Id { get; set; }
    public int UserId { get; set; }
    public AppUser User { get; set; } = null!;
    public DateTime Time { get; set; }
    public DateTime ReceivedAt { get; set; }
}

/// <summary>
/// One stay at the office, worked out from the day's punches (see <see cref="Services.VisitRules"/>):
/// in, and out (null while inside or when the last punch of the day had no pair).
/// </summary>
public class Visit
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public AppUser User { get; set; } = null!;
    public DateTime CheckIn { get; set; }
    public DateTime? CheckOut { get; set; }
}

/// <summary>Settings as key / value rows (see <see cref="Services.SettingsService"/>).</summary>
public class Setting
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}

/// <summary>Each time the bridge sent users or punches: what came and what changed. The last 100 are kept.</summary>
public class SyncLog
{
    public int Id { get; set; }
    public DateTime At { get; set; }
    public string? FromAddress { get; set; }
    public bool Success { get; set; }
    public string Text { get; set; } = "";
}
