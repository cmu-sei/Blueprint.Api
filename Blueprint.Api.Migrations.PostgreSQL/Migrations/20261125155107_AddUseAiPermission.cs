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
            // UseAi (31) is an enum value with nothing to store, and no role is given it here, seeded or custom: an AI call
            // costs money and sends MSEL content to the model provider, so an administrator grants it on purpose.
            // Administrator holds every permission already.
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // a role an administrator gave UseAi loses it, since the permission does not exist before this migration
            migrationBuilder.Sql(@"UPDATE system_roles SET permissions = array_remove(permissions, 31);");
        }
    }
}
