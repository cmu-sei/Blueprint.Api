// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

﻿using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Blueprint.Api.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class AddPlayerViewTemplate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "player_team_role_name",
                table: "teams",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "player_team_role_name",
                table: "team_users",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "player_view_stored_by",
                table: "msels",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "player_view_stored_date",
                table: "msels",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "player_view_stored_from_name",
                table: "msels",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "player_view_template_id",
                table: "msels",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "player_view_template_name",
                table: "msels",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "player_files",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuid_generate_v4()"),
                    msel_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: true),
                    content_type = table.Column<string>(type: "text", nullable: true),
                    size = table.Column<long>(type: "bigint", nullable: false),
                    data = table.Column<byte[]>(type: "bytea", nullable: true),
                    date_created = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    date_modified = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    created_by = table.Column<Guid>(type: "uuid", nullable: false),
                    modified_by = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_player_files", x => x.id);
                    table.ForeignKey(
                        name: "FK_player_files_msels_msel_id",
                        column: x => x.msel_id,
                        principalTable: "msels",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "player_file_teams",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuid_generate_v4()"),
                    player_file_id = table.Column<Guid>(type: "uuid", nullable: false),
                    team_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_player_file_teams", x => x.id);
                    table.ForeignKey(
                        name: "FK_player_file_teams_player_files_player_file_id",
                        column: x => x.player_file_id,
                        principalTable: "player_files",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_player_file_teams_teams_team_id",
                        column: x => x.team_id,
                        principalTable: "teams",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_player_file_teams_player_file_id_team_id",
                table: "player_file_teams",
                columns: new[] { "player_file_id", "team_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_player_file_teams_team_id",
                table: "player_file_teams",
                column: "team_id");

            migrationBuilder.CreateIndex(
                name: "IX_player_files_msel_id",
                table: "player_files",
                column: "msel_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "player_file_teams");

            migrationBuilder.DropTable(
                name: "player_files");

            migrationBuilder.DropColumn(
                name: "player_team_role_name",
                table: "teams");

            migrationBuilder.DropColumn(
                name: "player_team_role_name",
                table: "team_users");

            migrationBuilder.DropColumn(
                name: "player_view_stored_by",
                table: "msels");

            migrationBuilder.DropColumn(
                name: "player_view_stored_date",
                table: "msels");

            migrationBuilder.DropColumn(
                name: "player_view_stored_from_name",
                table: "msels");

            migrationBuilder.DropColumn(
                name: "player_view_template_id",
                table: "msels");

            migrationBuilder.DropColumn(
                name: "player_view_template_name",
                table: "msels");
        }
    }
}
