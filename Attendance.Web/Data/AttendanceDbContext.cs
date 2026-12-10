using Microsoft.EntityFrameworkCore;

namespace Attendance.Web.Data;

public class AttendanceDbContext(DbContextOptions<AttendanceDbContext> options) : DbContext(options)
{
    public DbSet<AppUser> Users => Set<AppUser>();
    public DbSet<Punch> Punches => Set<Punch>();
    public DbSet<Visit> Visits => Set<Visit>();
    public DbSet<Setting> Settings => Set<Setting>();
    public DbSet<SyncLog> SyncLogs => Set<SyncLog>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<AppUser>(e =>
        {
            e.Property(u => u.Login).HasMaxLength(40);
            e.Property(u => u.Pin).HasMaxLength(20);
            e.Property(u => u.Name).HasMaxLength(100);
            e.Property(u => u.NameKey).HasMaxLength(100);
            e.Property(u => u.Role).HasMaxLength(20);
            e.Property(u => u.SecurityStamp).HasMaxLength(40);
            e.HasIndex(u => u.Login).IsUnique();
            e.HasIndex(u => u.NameKey);
        });

        b.Entity<Punch>(e =>
        {
            // The same punch sent twice (resent after a lost answer, or a sync of old punches) is kept once.
            e.HasIndex(p => new { p.UserId, p.Time }).IsUnique();
            e.HasOne(p => p.User).WithMany().HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Visit>(e =>
        {
            e.HasIndex(v => new { v.UserId, v.CheckIn });
            e.HasIndex(v => v.CheckIn);
            e.HasOne(v => v.User).WithMany().HasForeignKey(v => v.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Setting>(e =>
        {
            e.HasKey(s => s.Key);
            e.Property(s => s.Key).HasMaxLength(60);
        });

        b.Entity<SyncLog>(e =>
        {
            e.Property(s => s.FromAddress).HasMaxLength(60);
            e.Property(s => s.Text).HasMaxLength(1000);
            e.HasIndex(s => s.At);
        });
    }
}
