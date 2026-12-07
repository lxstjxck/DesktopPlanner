using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DesktopPlanner.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class NotePages : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "NotePages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Position = table.Column<int>(type: "INTEGER", nullable: false),
                    Text = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NotePages", x => x.Id);
                });

            migrationBuilder.Sql("""
                INSERT INTO NotePages (Id, Position, Text)
                SELECT printf('%08X-0000-0000-0000-000000000001', Id & 4294967295),
                    ROW_NUMBER() OVER (ORDER BY CASE WHEN Id = 1 THEN 0 ELSE 1 END, Id) - 1, Text
                FROM Notes;
                INSERT INTO NotePages (Id, Position, Text)
                SELECT '00000000-0000-0000-0000-000000000001', 0, ''
                WHERE NOT EXISTS (SELECT 1 FROM NotePages);
                """);
            migrationBuilder.DropTable(name: "Notes");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Notes",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Text = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Notes", x => x.Id);
                });

            migrationBuilder.Sql("""
                INSERT INTO Notes (Id, Text)
                SELECT ROW_NUMBER() OVER (ORDER BY Position, Id), Text FROM NotePages;
                DELETE FROM AppSetting WHERE Key = 'ActiveNotePage';
                """);
            migrationBuilder.DropTable(name: "NotePages");
        }
    }
}
