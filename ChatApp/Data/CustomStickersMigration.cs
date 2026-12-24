using ChatApp.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ChatApp.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261130100000_CustomStickers")]
public sealed class CustomStickers : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<string>("sticker_name", "private_media_assets", type: "character varying(80)", maxLength: 80, nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn("sticker_name", "private_media_assets");
}
