using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Attendance.Web.Data.Migrations;

/// <inheritdoc />
public partial class _20261210042443_Initial : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Settings",
            columns: table => new
            {
                Key = table.Column<string>(type: "TEXT", maxLength: 60, nullable: false),
                Value = table.Column<string>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Settings", x => x.Key);
            });

        migrationBuilder.CreateTable(
            name: "SyncLogs",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                At = table.Column<DateTime>(type: "TEXT", nullable: false),
                FromAddress = table.Column<string>(type: "TEXT", maxLength: 60, nullable: true),
                Success = table.Column<bool>(type: "INTEGER", nullable: false),
                Text = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SyncLogs", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "Users",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Login = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                Pin = table.Column<string>(type: "TEXT", maxLength: 20, nullable: true),
                Name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                NameKey = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                Role = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                PasswordHash = table.Column<string>(type: "TEXT", nullable: false),
                MustChangePassword = table.Column<bool>(type: "INTEGER", nullable: false),
                IsBlocked = table.Column<bool>(type: "INTEGER", nullable: false),
                FailedLogins = table.Column<int>(type: "INTEGER", nullable: false),
                LockedUntil = table.Column<DateTime>(type: "TEXT", nullable: true),
                SecurityStamp = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                LastLoginAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                PasswordChangedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Users", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "Punches",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                UserId = table.Column<int>(type: "INTEGER", nullable: false),
                Time = table.Column<DateTime>(type: "TEXT", nullable: false),
                ReceivedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Punches", x => x.Id);
                table.ForeignKey(
                    name: "FK_Punches_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "Visits",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                UserId = table.Column<int>(type: "INTEGER", nullable: false),
                CheckIn = table.Column<DateTime>(type: "TEXT", nullable: false),
                CheckOut = table.Column<DateTime>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Visits", x => x.Id);
                table.ForeignKey(
                    name: "FK_Visits_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Punches_UserId_Time",
            table: "Punches",
            columns: new[] { "UserId", "Time" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_SyncLogs_At",
            table: "SyncLogs",
            column: "At");

        migrationBuilder.CreateIndex(
            name: "IX_Users_Login",
            table: "Users",
            column: "Login",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Users_NameKey",
            table: "Users",
            column: "NameKey");

        migrationBuilder.CreateIndex(
            name: "IX_Visits_CheckIn",
            table: "Visits",
            column: "CheckIn");

        migrationBuilder.CreateIndex(
            name: "IX_Visits_UserId_CheckIn",
            table: "Visits",
            columns: new[] { "UserId", "CheckIn" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Punches");

        migrationBuilder.DropTable(
            name: "Settings");

        migrationBuilder.DropTable(
            name: "SyncLogs");

        migrationBuilder.DropTable(
            name: "Visits");

        migrationBuilder.DropTable(
            name: "Users");
    }
}
