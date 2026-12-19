using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Content.Server.Database.Migrations.Postgres;

[DbContext(typeof(PostgresServerDbContext))]
[Migration("20261219120000_PrivateLoadouts")]
public sealed class PrivateLoadouts : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable("private_loadout_changes", columns: table => new
        {
            item = table.Column<string>(nullable: false),
            revision = table.Column<long>(nullable: false),
            user_id = table.Column<Guid>(nullable: false),
            account = table.Column<string>(nullable: false),
            granted = table.Column<bool>(nullable: false),
            operator_name = table.Column<string>(nullable: false),
            comment = table.Column<string>(nullable: false),
            changed_at = table.Column<long>(nullable: false),
        }, constraints: table => table.PrimaryKey("PK_private_loadout_changes", row => new { row.item, row.revision }));
        migrationBuilder.CreateIndex("IX_private_loadout_changes_user_id_item_revision",
            "private_loadout_changes", new[] { "user_id", "item", "revision" });
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("private_loadout_changes");
}
