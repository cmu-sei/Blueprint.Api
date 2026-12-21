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
/// The <c>AddUseAiPermission</c> migration leaves every role as it was: an AI call costs money and sends MSEL content to
/// the model provider, so an administrator grants UseAi on purpose.
/// </summary>
/// <remarks>
/// The test takes its own database back to the migration before, seeds a custom role, then migrates to the latest again.
/// </remarks>
public class AddUseAiPermissionMigrationTests(DatabaseFixture fixture) : DatabaseTestBase(fixture)
{
    /// <summary>
    /// A custom role that can create, edit and manage MSELs keeps exactly the permissions it had, and the seeded Content
    /// Developer role does not get UseAi either.
    /// </summary>
    [Fact]
    public async Task Upgrade_GivesNoRoleUseAi()
    {
        var custom = new SystemRoleEntity
        {
            Id = Guid.NewGuid(),
            Name = "Exercise Planner",
            Permissions = [SystemPermission.CreateMsels, SystemPermission.EditMsels, SystemPermission.ManageMsels]
        };

        var roles = await Upgrade(custom);

        Assert.Equal(custom.Permissions, roles.Single(r => r.Id == custom.Id).Permissions);
        Assert.DoesNotContain(SystemPermission.UseAi, roles.Single(r => r.Id == SystemRoleDefaults.ContentDeveloperRoleId).Permissions);
    }

    /// <summary>Re-applies the migrations from <c>AddUseAiPermission</c> on over <paramref name="role"/> and returns every role.</summary>
    private async Task<List<SystemRoleEntity>> Upgrade(SystemRoleEntity role)
    {
        var migrations = Db.Database.GetMigrations().ToList();
        var addUseAi = migrations.Single(x => x.EndsWith("_AddUseAiPermission"));
        var before = migrations[migrations.IndexOf(addUseAi) - 1];
        var migrator = Db.GetService<IMigrator>();

        await migrator.MigrateAsync(before, Ct);
        await Seed(role);
        await migrator.MigrateAsync(null, Ct);

        return await ReadBack(db => db.SystemRoles.AsNoTracking().ToListAsync(Ct));
    }
}
