using ChatApp.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ChatApp.Migrations;

// The model snapshot already contains these fields, but some databases never received the migration.
[DbContext(typeof(AppDbContext))]
[Migration("20261225000000_EnsureModerationAndExpiry")]
public sealed class EnsureModerationAndExpiry : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            ALTER TABLE users
                ADD COLUMN IF NOT EXISTS role integer NOT NULL DEFAULT 0,
                ADD COLUMN IF NOT EXISTS is_flagged boolean NOT NULL DEFAULT false,
                ADD COLUMN IF NOT EXISTS restricted_until timestamp with time zone;
            ALTER TABLE conversations ADD COLUMN IF NOT EXISTS default_message_ttl_seconds integer;
            ALTER TABLE messages
                ADD COLUMN IF NOT EXISTS ttl_seconds integer,
                ADD COLUMN IF NOT EXISTS expires_at timestamp with time zone;
            CREATE INDEX IF NOT EXISTS ix_messages_expires_at ON messages (expires_at);
            """);

    // A rollback must preserve existing restrictions and expiry settings.
    protected override void Down(MigrationBuilder migrationBuilder) { }
}
