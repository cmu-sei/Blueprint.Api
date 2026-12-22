// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Blueprint.Api.Data.Models;

namespace Blueprint.Api.Infrastructure;

/// <summary>
/// What an import reads from a MSEL or catalog file. The file is read straight into the entities that are
/// saved, so only the links to the item's own content are followed; anything else a file links to is left out.
/// </summary>
/// <remarks>
/// A link that is not followed is still read and then dropped, as a file may define an object there that it
/// refers to later. A new navigation has to be added here to be imported.
/// </remarks>
public static class ImportFileContent
{
    // Team members are read to be counted, and competencies to be matched; the import then clears both.
    private static readonly HashSet<(Type, string)> _msel =
    [
        (typeof(MselEntity), nameof(MselEntity.Moves)),
        (typeof(MselEntity), nameof(MselEntity.DataFields)),
        (typeof(MselEntity), nameof(MselEntity.ScenarioEvents)),
        (typeof(MselEntity), nameof(MselEntity.Teams)),
        (typeof(MselEntity), nameof(MselEntity.Organizations)),
        (typeof(MselEntity), nameof(MselEntity.Networks)),
        (typeof(MselEntity), nameof(MselEntity.Hosts)),
        (typeof(MselEntity), nameof(MselEntity.ScoringModel)),
        (typeof(MselEntity), nameof(MselEntity.CasterExport)),
        (typeof(MselEntity), nameof(MselEntity.Cards)),
        (typeof(MselEntity), nameof(MselEntity.CiteDuties)),
        (typeof(MselEntity), nameof(MselEntity.CiteActions)),
        (typeof(MselEntity), nameof(MselEntity.PlayerApplications)),
        (typeof(MselEntity), nameof(MselEntity.Pages)),
        (typeof(MselEntity), nameof(MselEntity.MselCompetencies)),
        (typeof(MselEntity), nameof(MselEntity.MselTechniques)),
        (typeof(DataFieldEntity), nameof(DataFieldEntity.DataOptions)),
        (typeof(ScenarioEventEntity), nameof(ScenarioEventEntity.DataValues)),
        (typeof(ScenarioEventEntity), nameof(ScenarioEventEntity.SteamfitterTask)),
        (typeof(TeamEntity), nameof(TeamEntity.TeamUsers)),
        (typeof(TeamEntity), nameof(TeamEntity.UserTeamRoles)),
        (typeof(TeamEntity), nameof(TeamEntity.TeamCompetencies)),
        (typeof(NetworkEntity), nameof(NetworkEntity.Links)),
        (typeof(HostEntity), nameof(HostEntity.Interfaces)),
        (typeof(HostEntity), nameof(HostEntity.Links)),
        (typeof(MselScoringModelEntity), nameof(MselScoringModelEntity.Categories)),
        (typeof(MselScoringCategoryEntity), nameof(MselScoringCategoryEntity.Options)),
        (typeof(MselCasterExportEntity), nameof(MselCasterExportEntity.Directories)),
        (typeof(MselCasterExportDirectoryEntity), nameof(MselCasterExportDirectoryEntity.Files)),
        (typeof(CardEntity), nameof(CardEntity.CardTeams)),
        (typeof(PlayerApplicationEntity), nameof(PlayerApplicationEntity.PlayerApplicationTeams)),
        (typeof(MselCompetencyEntity), nameof(MselCompetencyEntity.Competency)),
        (typeof(TeamCompetencyEntity), nameof(TeamCompetencyEntity.Competency)),
        (typeof(CompetencyEntity), nameof(CompetencyEntity.CompetencyFramework)),
    ];

    private static readonly HashSet<(Type, string)> _catalog =
    [
        (typeof(CatalogEntity), nameof(CatalogEntity.InjectType)),
        (typeof(CatalogEntity), nameof(CatalogEntity.CatalogInjects)),
        (typeof(InjectTypeEntity), nameof(InjectTypeEntity.DataFields)),
        (typeof(DataFieldEntity), nameof(DataFieldEntity.DataOptions)),
        (typeof(CatalogInjectEntity), nameof(CatalogInjectEntity.Inject)),
        (typeof(InjectEntity), nameof(InjectEntity.DataValues)),
    ];

    /// <summary>A type info modifier that reads only a MSEL's own content from a MSEL file.</summary>
    public static void OfMsel(JsonTypeInfo typeInfo) => KeepOnly(typeInfo, _msel);

    /// <summary>A type info modifier that reads only a catalog's own content from a catalog file.</summary>
    public static void OfCatalog(JsonTypeInfo typeInfo) => KeepOnly(typeInfo, _catalog);

    private static void KeepOnly(JsonTypeInfo typeInfo, HashSet<(Type, string)> content)
    {
        if (typeInfo.Kind != JsonTypeInfoKind.Object)
            return;
        foreach (var property in typeInfo.Properties)
        {
            if (property.Set != null && LinksToAnEntity(property.PropertyType) && !content.Contains((typeInfo.Type, property.Name)))
                property.Set = (_, _) => { };
        }
    }

    private static bool LinksToAnEntity(Type type)
    {
        if (type.IsGenericType && typeof(IEnumerable).IsAssignableFrom(type))
            type = type.GetGenericArguments().Last();
        return type.Namespace == typeof(MselEntity).Namespace && type.Name.EndsWith("Entity");
    }
}
