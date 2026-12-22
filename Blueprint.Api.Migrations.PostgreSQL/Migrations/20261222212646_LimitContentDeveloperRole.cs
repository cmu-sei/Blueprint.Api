// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Blueprint.Api.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class LimitContentDeveloperRole : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Only a role that still has the seeded permissions, in any order, so one an administrator
            // changed is left alone. UseAi (31) is the exception: earlier builds and administrators add it, so a
            // role with the seeded permissions and UseAi is limited too, and keeps UseAi.
            migrationBuilder.Sql(
                "UPDATE system_roles SET permissions = CASE WHEN 31 = ANY(permissions) THEN ARRAY[1, 31] ELSE ARRAY[1] END " +
                "WHERE id = 'd80b73c3-95d7-4468-8650-c62bbd082507' AND NOT all_permissions " +
                "AND permissions @> ARRAY[1, 2, 3, 4] AND permissions <@ ARRAY[1, 2, 3, 4, 31];");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The role keeps the permissions it has. A role the upgrade limited can't be told from one an administrator
            // had already limited the same way, and giving that one the old permissions would widen it.
        }
    }
}
