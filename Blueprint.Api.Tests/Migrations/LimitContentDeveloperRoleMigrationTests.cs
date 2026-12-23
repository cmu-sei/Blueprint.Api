// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Blueprint.Api.Data.Enumerations;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Blueprint.Api.Tests.Migrations;

/// <summary>
/// The <c>LimitContentDeveloperRole</c> migration: it takes the permissions over other people's content away from
/// the seeded Content Developer role, but only where the role still has the old seeded permissions.
/// </summary>
/// <remarks>
/// Each test takes its own database to one side of the migration, sets the role, then crosses the migration.
/// </remarks>
public class LimitContentDeveloperRoleMigrationTests(DatabaseFixture fixture) : DatabaseTestBase(fixture)
{
    private static readonly SystemPermission[] Old = [SystemPermission.CreateMsels, SystemPermission.ViewMsels, SystemPermission.EditMsels, SystemPermission.ManageMsels];
    private static readonly SystemPermission[] New = [SystemPermission.CreateMsels];
    private static readonly SystemPermission[] Edited = [.. Old, SystemPermission.ManageUsers];

    /// <summary>The Roles page can store the same permissions in another order.</summary>
    [Fact]
    public async Task Up_limits_the_seeded_role()
    {
        Assert.Equal(New.Order(), await Cross([.. Old.Reverse()], revert: false));
    }

    /// <summary>Earlier builds and administrators add UseAI to the seeded permissions.</summary>
    [Fact]
    public async Task Up_limits_the_seeded_role_with_UseAI_and_keeps_UseAI()
    {
        Assert.Equal([SystemPermission.CreateMsels, SystemPermission.UseAI], await Cross([.. Old, SystemPermission.UseAI], revert: false));
    }

    [Fact]
    public async Task Up_keeps_a_role_an_administrator_added_to()
    {
        Assert.Equal(Edited.Order(), await Cross(Edited, revert: false));
    }

    [Fact]
    public async Task Up_keeps_a_role_an_administrator_removed_from()
    {
        Assert.Equal(Old.Skip(1).Order(), await Cross([.. Old.Skip(1)], revert: false));
    }

    /// <summary>An administrator can have limited the role before the upgrade did, and a rollback must not widen it.</summary>
    [Fact]
    public async Task Down_keeps_the_limited_role()
    {
        Assert.Equal(New.Order(), await Cross(New, revert: true));
    }

    [Fact]
    public async Task Down_keeps_a_role_an_administrator_changed()
    {
        Assert.Equal(Edited.Order(), await Cross(Edited, revert: true));
    }

    /// <summary>Takes the database to one side of the migration, gives the role <paramref name="permissions"/>,
    /// crosses the migration, and returns the permissions it ends with.</summary>
    private async Task<IEnumerable<SystemPermission>> Cross(SystemPermission[] permissions, bool revert)
    {
        var migrations = Db.Database.GetMigrations().ToList();
        var target = migrations.Single(x => x.EndsWith("_LimitContentDeveloperRole"));
        var before = migrations[migrations.IndexOf(target) - 1];
        var migrator = Db.GetService<IMigrator>();
        var stored = permissions.Select(x => (int)x).ToArray();

        await migrator.MigrateAsync(revert ? target : before, Ct);
        await Db.Database.ExecuteSqlAsync(
            $"UPDATE system_roles SET permissions = {stored} WHERE id = {SystemRoleDefaults.ContentDeveloperRoleId}", Ct);
        await migrator.MigrateAsync(revert ? before : target, Ct);

        return (await ReadBack(db => db.SystemRoles.AsNoTracking()
            .SingleAsync(x => x.Id == SystemRoleDefaults.ContentDeveloperRoleId, Ct))).Permissions.Order();
    }
}
