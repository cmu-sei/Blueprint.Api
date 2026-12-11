// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

﻿using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Blueprint.Api.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class AddUseAiPermission : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Append to each role's list instead of replacing it, so a role an administrator has edited keeps its changes.
            // Every role that can create (1) or edit (3) MSELs gets UseAi (31), seeded or not, so nobody loses AI when this
            // ships; an administrator removes it from a role to take AI away. Administrator holds every permission already.
            migrationBuilder.Sql(@"UPDATE system_roles SET permissions = array_append(permissions, 31)
                WHERE (1 = ANY(permissions) OR 3 = ANY(permissions)) AND NOT (31 = ANY(permissions));");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"UPDATE system_roles SET permissions = array_remove(permissions, 31);");
        }
    }
}
