// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Linq;
using System.Threading.Tasks;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Blueprint.Api.Tests.Migrations;

/// <summary>
/// The <c>UpdateContentDeveloperRoleDescription</c> migration: it corrects the seeded Content Developer
/// description, but only where the row still has the old seeded text.
/// </summary>
/// <remarks>
/// Each test takes its own database to one side of the migration, sets the description, then crosses the
/// migration.
/// </remarks>
public class UpdateContentDeveloperRoleDescriptionMigrationTests(DatabaseFixture fixture) : DatabaseTestBase(fixture)
{
    private const string OldDescription = "Can create and manage their own MSELs.";
    private const string NewDescription = "Can create, view, edit, and manage all MSELs.";

    [Fact]
    public async Task Up_ReplacesTheOldSeededDescription()
    {
        Assert.Equal(NewDescription, await Migrate(OldDescription));
    }

    [Fact]
    public async Task Up_KeepsADescriptionAnAdministratorChanged()
    {
        Assert.Equal("Our own wording", await Migrate("Our own wording"));
    }

    [Fact]
    public async Task Down_RestoresTheOldSeededDescription()
    {
        Assert.Equal(OldDescription, await Revert(NewDescription));
    }

    [Fact]
    public async Task Down_KeepsADescriptionAnAdministratorChanged()
    {
        Assert.Equal("Our own wording", await Revert("Our own wording"));
    }

    /// <summary>The model's seed matches what the migration writes, so the next migration scaffolds no change.</summary>
    [Fact]
    public void Seed_UsesTheNewDescription()
    {
        var seeded = Db.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(SystemRoleEntity))!.GetSeedData()
            .Single(x => (Guid)x[nameof(SystemRoleEntity.Id)] == SystemRoleDefaults.ContentDeveloperRoleId);

        Assert.Equal(NewDescription, seeded[nameof(SystemRoleEntity.Description)]);
    }

    /// <summary>Re-applies the migration over a Content Developer row holding <paramref name="description"/>.</summary>
    private Task<string> Migrate(string description) => Run(description, revert: false);

    /// <summary>Reverts the migration over a Content Developer row holding <paramref name="description"/>.</summary>
    private Task<string> Revert(string description) => Run(description, revert: true);

    /// <summary>
    /// Takes the database to one side of the migration, sets the Content Developer description, crosses the
    /// migration, and returns the description it ends with.
    /// </summary>
    private async Task<string> Run(string description, bool revert)
    {
        var migrations = Db.Database.GetMigrations().ToList();
        var target = migrations.Single(x => x.EndsWith("_UpdateContentDeveloperRoleDescription"));
        var before = migrations[migrations.IndexOf(target) - 1];
        var migrator = Db.GetService<IMigrator>();

        await migrator.MigrateAsync(revert ? target : before, Ct);
        await Db.Database.ExecuteSqlAsync(
            $"UPDATE system_roles SET description = {description} WHERE id = {SystemRoleDefaults.ContentDeveloperRoleId}", Ct);
        await migrator.MigrateAsync(revert ? before : target, Ct);

        return await ReadBack(db => db.SystemRoles.AsNoTracking()
            .Where(x => x.Id == SystemRoleDefaults.ContentDeveloperRoleId)
            .Select(x => x.Description)
            .SingleAsync(Ct));
    }
}
