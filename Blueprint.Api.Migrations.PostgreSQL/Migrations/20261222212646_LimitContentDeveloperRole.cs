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
            // changed is left alone.
            migrationBuilder.Sql(
                "UPDATE system_roles SET permissions = ARRAY[1] " +
                "WHERE id = 'd80b73c3-95d7-4468-8650-c62bbd082507' AND NOT all_permissions " +
                "AND permissions @> ARRAY[1, 2, 3, 4] AND permissions <@ ARRAY[1, 2, 3, 4];");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Only a role that still has the seeded permissions, in any order, so one an administrator
            // changed is left alone.
            migrationBuilder.Sql(
                "UPDATE system_roles SET permissions = ARRAY[1, 2, 3, 4] " +
                "WHERE id = 'd80b73c3-95d7-4468-8650-c62bbd082507' AND NOT all_permissions " +
                "AND permissions @> ARRAY[1] AND permissions <@ ARRAY[1];");
        }
    }
}
