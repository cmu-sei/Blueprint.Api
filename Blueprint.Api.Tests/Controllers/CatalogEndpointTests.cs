// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Blueprint.Api.Data.Enumerations;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Blueprint.Api.Tests.Controllers;

/// <summary>
/// <c>CatalogService</c> / <c>CatalogController</c> - the ten routes over catalogs, the reusable libraries
/// of injects a MSEL's timeline is filled from. Reads want <c>ViewCatalogs</c> or a unit the catalog is
/// assigned to (<c>CatalogViewRequirement</c>); writes want <c>ManageCatalogs</c> and consult no unit.
/// </summary>
/// <remarks>
/// 401 and 403 for these routes live in <see cref="RouteAuthorizationTests"/>; this file covers the happy
/// path and the not-found path per route, per the thin protocol.
/// <para />
/// The two file routes speak a different dialect from the rest of the API: both build their own
/// <c>JsonSerializerOptions</c> with <c>ReferenceHandler.Preserve</c>, so the file is PascalCase behind an
/// <c>$id</c>/<c>$values</c> wrapper with raw integers where every response is camelCase with <c>int</c> as
/// a JSON string. The pair agrees with itself, so a downloaded file uploads.
/// </remarks>
public class CatalogEndpointTests(DatabaseFixture fixture, BlueprintAppFactory factory)
    : ApiTestBase(fixture, factory), IClassFixture<BlueprintAppFactory>
{
    // ---------------------------------------------------------------------------------------------
    // GET catalogs, GET my-catalogs, GET users/{userId}/catalogs
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task GetAll_WithViewCatalogs_ReturnsEveryCatalog()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.ViewCatalogs).SeedAsync();
        var injectType = TestData.InjectType();
        await Seed(injectType);
        var mine = TestData.Catalog(injectType.Id, actor.Id);
        var theirs = TestData.Catalog(injectType.Id);
        await Seed(mine, theirs);

        var catalogs = await Get<List<ViewModels.Catalog>>(Client(actor), "api/catalogs");

        Assert.Equal(2, catalogs.Count);
        Assert.Contains(mine.Id, catalogs.Select(x => x.Id));
        Assert.Contains(theirs.Id, catalogs.Select(x => x.Id));
    }

    /// <summary>Get mine with no permissions returns the callers own public and unit catalogs.</summary>
    [Fact]
    public async Task GetMine_WithNoPermissions_ReturnsTheCallersOwnPublicAndUnitCatalogs()
    {
        var actor = await Actor().SeedAsync();
        var injectType = TestData.InjectType();
        var unit = TestData.Unit();
        await Seed(injectType, unit);
        var mine = TestData.Catalog(injectType.Id, actor.Id);
        var open = TestData.Catalog(injectType.Id, isPublic: true);
        var viaUnit = TestData.Catalog(injectType.Id);
        var hidden = TestData.Catalog(injectType.Id);
        await Seed(mine, open, viaUnit, hidden);
        await Seed(
            TestData.UnitUser(actor.Id, unit.Id),
            TestData.CatalogUnit(unit.Id, viaUnit.Id));

        var catalogs = await Get<List<ViewModels.Catalog>>(Client(actor), "api/my-catalogs");

        var ids = catalogs.Select(x => x.Id).ToList();
        Assert.Equal(3, ids.Count);
        Assert.Contains(mine.Id, ids);
        Assert.Contains(open.Id, ids);
        Assert.Contains(viaUnit.Id, ids);
        Assert.DoesNotContain(hidden.Id, ids);
    }

    [Fact]
    public async Task GetUserCatalogs_WithManageUsers_ReturnsThatUsersCatalogs()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageUsers).SeedAsync();
        var injectType = TestData.InjectType();
        var other = TestData.User();
        await Seed(injectType, other);
        var theirs = TestData.Catalog(injectType.Id, other.Id);
        var mine = TestData.Catalog(injectType.Id, actor.Id);
        await Seed(theirs, mine);

        var catalogs = await Get<List<ViewModels.Catalog>>(
            Client(actor), $"api/users/{other.Id}/catalogs");

        Assert.Single(catalogs);
        Assert.Equal(theirs.Id, catalogs[0].Id);
    }

    [Fact]
    public async Task GetUserCatalogs_for_the_callers_own_id_without_ManageUsers_returns_its_catalogs()
    {
        var actor = await Actor().SeedAsync();
        var injectType = TestData.InjectType();
        var other = TestData.User();
        await Seed(injectType, other);
        var mine = TestData.Catalog(injectType.Id, actor.Id);
        var theirs = TestData.Catalog(injectType.Id, other.Id);
        await Seed(mine, theirs);

        var catalogs = await Get<List<ViewModels.Catalog>>(
            Client(actor), $"api/users/{actor.Id}/catalogs");

        Assert.Equal(mine.Id, Assert.Single(catalogs).Id);
    }

    // ---------------------------------------------------------------------------------------------
    // GET catalogs/{id}
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Get_WithViewCatalogs_Is200()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.ViewCatalogs).SeedAsync();
        var (_, catalog) = await SeedCatalog();

        var answered = await Get<ViewModels.Catalog>(Client(actor), $"api/catalogs/{catalog.Id}");

        Assert.Equal(catalog.Id, answered.Id);
        Assert.Equal(catalog.Name, answered.Name);
        Assert.False(answered.IsPublic);
    }

    /// <remarks>
    /// The minimum a caller can hold and still read a private catalog: membership of a unit it is assigned
    /// to, which is all <c>CatalogViewRequirement</c> asks for.
    /// </remarks>
    [Fact]
    public async Task Get_ForAMemberOfAUnitTheCatalogIsAssignedTo_Is200()
    {
        var actor = await Actor().SeedAsync();
        var (_, catalog) = await SeedCatalog();
        var unit = TestData.Unit();
        await Seed(unit);
        await Seed(
            TestData.UnitUser(actor.Id, unit.Id),
            TestData.CatalogUnit(unit.Id, catalog.Id));

        var response = await Client(actor).GetAsync($"api/catalogs/{catalog.Id}", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>Get for an id that is not there is answered with a 204.</summary>
    [Fact]
    public async Task Get_ForAnIdThatIsNotThere_Is204()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.ViewCatalogs).SeedAsync();

        var response = await Client(actor).GetAsync($"api/catalogs/{Guid.NewGuid()}", Ct);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync(Ct));
    }

    // ---------------------------------------------------------------------------------------------
    // POST catalogs
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Create_WithManageCatalogs_Is201()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageCatalogs).SeedAsync();
        var injectType = TestData.InjectType();
        await Seed(injectType);

        var response = await Client(actor).PostAsJsonAsync(
            "api/catalogs", Body(injectType.Id) with { name = "new-catalog" }, Ct);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<ViewModels.Catalog>(JsonOptions, Ct);
        Assert.Equal("new-catalog", created.Name);
        Assert.Equal(actor.Id, created.CreatedBy);
        Assert.EndsWith($"/api/catalogs/{created.Id}", response.Headers.Location.ToString());

        var stored = await ReadBack(rb => rb.Catalogs.SingleOrDefaultAsync(x => x.Id == created.Id, Ct));
        Assert.Equal(injectType.Id, stored.InjectTypeId);
    }

    // ---------------------------------------------------------------------------------------------
    // POST catalogs/{id}/copy
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Copy_WithManageCatalogs_Is201()
    {
        var actor = await Actor().WithName("Copier").WithSystemPermissions(SystemPermission.ManageCatalogs)
            .SeedAsync();
        var (injectType, catalog) = await SeedCatalog(isPublic: true);
        var inject = TestData.Inject(injectType.Id);
        await Seed(inject);
        await Seed(TestData.CatalogInject(catalog.Id, inject.Id));

        var response = await Client(actor).PostAsync($"api/catalogs/{catalog.Id}/copy", null, Ct);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var copy = await response.Content.ReadFromJsonAsync<ViewModels.Catalog>(JsonOptions, Ct);
        Assert.NotEqual(catalog.Id, copy.Id);
        Assert.Equal($"{catalog.Name} - Copier", copy.Name);
        Assert.False(copy.IsPublic);

        await using var context = NewContext();
        Assert.Equal(actor.Id, (await context.Catalogs.SingleAsync(x => x.Id == copy.Id, Ct)).CreatedBy);
        Assert.Single(await context.CatalogInjects.Where(x => x.CatalogId == copy.Id).ToListAsync(Ct));
    }

    /// <summary>Copy for an id that is not there is answered with a 500.</summary>
    [Fact]
    public async Task Copy_ForAnIdThatIsNotThere_Is500()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageCatalogs).SeedAsync();

        var response = await Client(actor).PostAsync($"api/catalogs/{Guid.NewGuid()}/copy", null, Ct);

        var failure = await AssertJsonError<Blueprint.Api.ViewModels.ApiError>(HttpStatusCode.InternalServerError, response);
        Assert.Equal("Object reference not set to an instance of an object.", failure.Title);
        Assert.Contains("CatalogService.privateCatalogCopyAsync", failure.Detail);
    }

    // ---------------------------------------------------------------------------------------------
    // PUT catalogs/{id}
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Update_WithManageCatalogs_Is200()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageCatalogs).SeedAsync();
        var (injectType, catalog) = await SeedCatalog();

        var response = await Client(actor).PutAsJsonAsync(
            $"api/catalogs/{catalog.Id}",
            Body(injectType.Id) with { id = catalog.Id, name = "renamed", isPublic = true },
            Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var stored = await ReadBack(rb => rb.Catalogs.SingleAsync(x => x.Id == catalog.Id, Ct));
        Assert.Equal("renamed", stored.Name);
        Assert.True(stored.IsPublic);
    }

    [Fact]
    public async Task Update_ForAnIdThatIsNotThere_Is404()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageCatalogs).SeedAsync();
        var injectType = TestData.InjectType();
        await Seed(injectType);
        var id = Guid.NewGuid();

        var response = await Client(actor).PutAsJsonAsync(
            $"api/catalogs/{id}", Body(injectType.Id) with { id = id }, Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ---------------------------------------------------------------------------------------------
    // DELETE catalogs/{id}
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Delete_WithManageCatalogs_Is204()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageCatalogs).SeedAsync();
        var (_, catalog) = await SeedCatalog();

        var response = await Client(actor).DeleteAsync($"api/catalogs/{catalog.Id}", Ct);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(await ReadBack(rb => rb.Catalogs.Where(x => x.Id == catalog.Id).ToListAsync(Ct)));
    }

    [Fact]
    public async Task Delete_ForAnIdThatIsNotThere_Is404()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageCatalogs).SeedAsync();

        var response = await Client(actor).DeleteAsync($"api/catalogs/{Guid.NewGuid()}", Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ---------------------------------------------------------------------------------------------
    // GET catalogs/{id}/json, POST catalogs/json
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task DownloadJson_WithManageCatalogs_IsAFileNamedForTheCatalog()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageCatalogs).SeedAsync();
        var (_, catalog) = await SeedCatalog();

        var response = await Client(actor).GetAsync($"api/catalogs/{catalog.Id}/json", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/octet-stream", response.Content.Headers.ContentType.MediaType);
        Assert.Equal($"{catalog.Name}.json", response.Content.Headers.ContentDisposition.FileNameStar);
        Assert.Contains($"\"{catalog.Name}\"", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task DownloadJson_ForAnIdThatIsNotThere_Is404()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageCatalogs).SeedAsync();

        var response = await Client(actor).GetAsync($"api/catalogs/{Guid.NewGuid()}/json", Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    /// <remarks>
    /// The round trip is the test: <c>UploadJsonAsync</c> routes the file through the same
    /// <c>privateCatalogCopyAsync</c> the copy route uses, so an uploaded catalog is a copy of the one the
    /// file came from - a fresh id, the uploader's name appended and <c>IsPublic</c> forced false.
    /// </remarks>
    [Fact]
    public async Task UploadJson_TakesADownloadedFileAndMakesACopyOfIt()
    {
        var actor = await Actor().WithName("Uploader").WithSystemPermissions(SystemPermission.ManageCatalogs)
            .SeedAsync();
        var (_, catalog) = await SeedCatalog(isPublic: true);
        var file = await Client(actor).GetStringAsync($"api/catalogs/{catalog.Id}/json", Ct);

        var response = await UploadJson(Client(actor), file);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var uploaded = await response.Content.ReadFromJsonAsync<ViewModels.Catalog>(JsonOptions, Ct);
        Assert.NotEqual(catalog.Id, uploaded.Id);
        Assert.Equal($"{catalog.Name} - Uploader", uploaded.Name);
        Assert.False(uploaded.IsPublic);
        Assert.Equal(2, await ReadBack(rb => rb.Catalogs.CountAsync(Ct)));
    }

    /// <summary>Only the catalog's own content is saved; units and users a file links to are left out.</summary>
    [Fact]
    public async Task UploadJson_SavesNothingButTheCatalogsOwnContent()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageCatalogs).SeedAsync();
        var unit = new UnitEntity { Id = Guid.NewGuid(), Name = "From the file", ShortName = "F" };
        unit.UnitUsers.Add(new UnitUserEntity { Id = Guid.NewGuid(), User = new UserEntity { Id = Guid.NewGuid(), Name = "From the file" } });
        var injectType = TestData.InjectType();
        var catalog = TestData.Catalog(injectType.Id);
        catalog.InjectType = injectType;
        catalog.CatalogUnits.Add(new CatalogUnitEntity { Id = Guid.NewGuid(), Unit = unit });
        var file = ToFile(catalog);
        var before = await Counts();

        var response = await UploadJson(Client(actor), file);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(before, await Counts());
        var stored = await ReadBack(rb => rb.Catalogs.Include(x => x.InjectType).SingleAsync(Ct));
        Assert.Equal(injectType.Name, stored.InjectType.Name);

        Task<(int, int, int)> Counts() => ReadBack(async rb => (
            await rb.Users.CountAsync(Ct), await rb.Units.CountAsync(Ct), await rb.CatalogUnits.CountAsync(Ct)));
    }

    /// <summary>
    /// A file from another installation: nothing in it is here yet, or only an inject type and data field of the
    /// same names. All of the catalog's content is saved and joined up, as the uploader's.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UploadJson_FromAnotherInstallation_SavesAllOfTheCatalogsContent(bool hasSameNamedInjectType)
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageCatalogs).SeedAsync();
        var injectType = TestData.InjectType();
        var dataField = TestData.DataField(injectTypeId: injectType.Id, isTemplate: true);
        dataField.DataOptions.Add(TestData.DataOption(dataField.Id));
        injectType.DataFields.Add(dataField);
        var inject = TestData.Inject(injectType.Id);
        inject.DataValues.Add(TestData.DataValueOnInject(dataField.Id, inject.Id, "from the file"));
        inject.RequiresInjectId = Guid.NewGuid();
        var catalog = TestData.Catalog(injectType.Id);
        catalog.InjectType = injectType;
        catalog.ParentId = Guid.NewGuid();
        catalog.ListDataFields = dataField.Id.ToString();
        catalog.CatalogInjects.Add(new CatalogInjectEntity { Id = Guid.NewGuid(), CatalogId = catalog.Id, InjectId = inject.Id, Inject = inject });
        var file = ToFile(catalog);
        var here = TestData.InjectType();
        if (hasSameNamedInjectType)
        {
            here.Name = injectType.Name;
            await Seed(here);
            await Seed(TestData.DataField(injectTypeId: here.Id, name: dataField.Name, dataType: dataField.DataType));
        }

        var response = await UploadJson(Client(actor), file);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var stored = await ReadBack(rb => rb.Catalogs
            .Include(x => x.InjectType).ThenInclude(x => x.DataFields).ThenInclude(x => x.DataOptions)
            .Include(x => x.CatalogInjects).ThenInclude(x => x.Inject).ThenInclude(x => x.DataValues)
            .AsSplitQuery()
            .SingleAsync(Ct));
        Assert.Null(stored.ParentId);
        var storedField = Assert.Single(stored.InjectType.DataFields);
        var storedInject = Assert.Single(stored.CatalogInjects).Inject;
        var storedValue = Assert.Single(storedInject.DataValues);
        Assert.Equal(stored.InjectTypeId, storedInject.InjectTypeId);
        Assert.Null(storedInject.RequiresInjectId);
        Assert.Equal(storedField.Id, storedValue.DataFieldId);
        Assert.Equal("from the file", storedValue.Value);
        Assert.Equal(storedField.Id.ToString(), stored.ListDataFields);
        Assert.Equal([actor.Id, actor.Id], new[] { storedInject.CreatedBy, storedValue.CreatedBy });
        if (hasSameNamedInjectType)
        {
            Assert.Equal(here.Id, stored.InjectTypeId);
            return;
        }
        Assert.False(storedField.IsTemplate);
        var storedOption = Assert.Single(storedField.DataOptions);
        Assert.Equal(dataField.DataOptions.Single().OptionName, storedOption.OptionName);
        Assert.Equal(dataField.DataOptions.Single().OptionValue, storedOption.OptionValue);
        Assert.Equal([actor.Id, actor.Id, actor.Id], new[] { stored.InjectType.CreatedBy, storedField.CreatedBy, storedOption.CreatedBy });
    }

    /// <summary>
    /// A file whose inject types and parent are here already: a new inject keeps its own type, prerequisite and
    /// values, and the catalog keeps its parent. A value of a field that the inject's type doesn't have is left out.
    /// </summary>
    [Fact]
    public async Task UploadJson_WhoseTypesAreHere_KeepsEachInjectsOwnTypeAndValues()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageCatalogs).SeedAsync();
        var (injectType, parent) = await SeedCatalog();
        var otherType = TestData.InjectType();
        var msel = TestData.Msel();
        await Seed(otherType, msel);
        var otherField = TestData.DataField(injectTypeId: otherType.Id);
        var mselField = TestData.DataField(mselId: msel.Id);
        await Seed(otherField, mselField);
        var first = TestData.Inject(injectType.Id);
        first.DataValues.Add(TestData.DataValueOnInject(mselField.Id, first.Id, "a MSEL's field"));
        first.DataValues.Add(TestData.DataValueOnInject(otherField.Id, first.Id, "another type's field"));
        var second = TestData.Inject(otherType.Id);
        second.RequiresInjectId = first.Id;
        second.DataValues.Add(TestData.DataValueOnInject(otherField.Id, second.Id, "kept"));
        var catalog = TestData.Catalog(injectType.Id);
        catalog.InjectType = new InjectTypeEntity { Id = injectType.Id, Name = injectType.Name };
        catalog.ParentId = parent.Id;
        catalog.CatalogInjects.Add(new CatalogInjectEntity { Id = Guid.NewGuid(), CatalogId = catalog.Id, InjectId = first.Id, Inject = first });
        catalog.CatalogInjects.Add(new CatalogInjectEntity { Id = Guid.NewGuid(), CatalogId = catalog.Id, InjectId = second.Id, Inject = second });

        var response = await UploadJson(Client(actor), ToFile(catalog));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var stored = await ReadBack(rb => rb.Catalogs.SingleAsync(x => x.Id != parent.Id, Ct));
        Assert.Equal(parent.Id, stored.ParentId);
        var injects = await ReadBack(rb => rb.Injects.Include(x => x.DataValues).ToListAsync(Ct));
        var storedFirst = injects.Single(x => x.Name == first.Name);
        var storedSecond = injects.Single(x => x.Name == second.Name);
        Assert.Equal(injectType.Id, storedFirst.InjectTypeId);
        Assert.Empty(storedFirst.DataValues);
        Assert.Equal(otherType.Id, storedSecond.InjectTypeId);
        Assert.Equal(storedFirst.Id, storedSecond.RequiresInjectId);
        Assert.Equal((otherField.Id, "kept"), storedSecond.DataValues.Select(x => (x.DataFieldId, x.Value)).Single());
    }

    /// <summary>An inject type can have two fields of the same name; each keeps its own value.</summary>
    [Fact]
    public async Task UploadJson_WithTwoFieldsOfTheSameName_KeepsBothValues()
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageCatalogs).SeedAsync();
        var injectType = TestData.InjectType();
        var inject = TestData.Inject(injectType.Id);
        var here = TestData.InjectType();
        here.Name = injectType.Name;
        await Seed(here);
        // the file lists them in the other order
        for (var order = 2; order > 0; order--)
        {
            var dataField = TestData.DataField(injectTypeId: injectType.Id, name: "Notes", displayOrder: order);
            injectType.DataFields.Add(dataField);
            inject.DataValues.Add(TestData.DataValueOnInject(dataField.Id, inject.Id, $"value {order}"));
        }
        await Seed(
            TestData.DataField(injectTypeId: here.Id, name: "Notes", displayOrder: 1),
            TestData.DataField(injectTypeId: here.Id, name: "Notes", displayOrder: 2));
        var catalog = TestData.Catalog(injectType.Id);
        catalog.InjectType = injectType;
        catalog.CatalogInjects.Add(new CatalogInjectEntity { Id = Guid.NewGuid(), CatalogId = catalog.Id, InjectId = inject.Id, Inject = inject });

        var response = await UploadJson(Client(actor), ToFile(catalog));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var values = await ReadBack(rb => rb.DataValues.Include(x => x.DataField).ToListAsync(Ct));
        Assert.Equal([(1, "value 1"), (2, "value 2")], values.Select(x => (x.DataField.DisplayOrder, x.Value)).Order());
    }

    /// <summary>
    /// The inject type is here under the same id, but its fields changed since the export. A field here under another
    /// id is matched by name, and a file with a value for a field that is gone is refused rather than saved without it.
    /// </summary>
    [Theory]
    [InlineData("Notes", HttpStatusCode.OK)]
    [InlineData("Renamed", HttpStatusCode.BadRequest)]
    public async Task UploadJson_WhoseTypeHasOtherFieldsHere_LosesNoValues(string nameHere, HttpStatusCode expected)
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageCatalogs).SeedAsync();
        var here = TestData.InjectType();
        await Seed(here);
        var fieldHere = TestData.DataField(injectTypeId: here.Id, name: nameHere);
        await Seed(fieldHere);
        var injectType = new InjectTypeEntity { Id = here.Id, Name = here.Name };
        var dataField = TestData.DataField(injectTypeId: here.Id, name: "Notes");
        injectType.DataFields.Add(dataField);
        var blankField = TestData.DataField(injectTypeId: here.Id, name: "Never filled in");
        injectType.DataFields.Add(blankField);
        var inject = TestData.Inject(here.Id);
        inject.DataValues.Add(TestData.DataValueOnInject(dataField.Id, inject.Id, "kept"));
        // a real export has a blank row for a field nobody filled in
        inject.DataValues.Add(TestData.DataValueOnInject(blankField.Id, inject.Id, null));

        var response = await UploadJson(Client(actor), ToFile(CatalogOf(injectType, inject)));

        Assert.Equal(expected, response.StatusCode);
        var values = await ReadBack(rb => rb.DataValues.ToListAsync(Ct));
        if (expected == HttpStatusCode.OK)
            Assert.Equal((fieldHere.Id, "kept"), values.Select(x => (x.DataFieldId, x.Value)).Single());
        else
        {
            Assert.Empty(values);
            var problem = await response.Content.ReadAsStringAsync(Ct);
            Assert.Contains("Notes", problem);
            Assert.DoesNotContain("Never filled in", problem);
        }
    }

    /// <summary>An inject of a type that isn't here takes the catalog's type, unless it has values that would be lost.</summary>
    [Theory]
    [InlineData(null, HttpStatusCode.OK)]
    [InlineData("would be lost", HttpStatusCode.BadRequest)]
    public async Task UploadJson_WithAnInjectOfATypeThatIsNotHere(string value, HttpStatusCode expected)
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageCatalogs).SeedAsync();
        var here = TestData.InjectType();
        await Seed(here);
        var inject = TestData.Inject(Guid.NewGuid());
        inject.DataValues.Add(TestData.DataValueOnInject(Guid.NewGuid(), inject.Id, value));

        var response = await UploadJson(Client(actor), ToFile(CatalogOf(new InjectTypeEntity { Id = here.Id, Name = here.Name }, inject)));

        Assert.Equal(expected, response.StatusCode);
        var injects = await ReadBack(rb => rb.Injects.ToListAsync(Ct));
        if (expected == HttpStatusCode.OK)
            Assert.Equal(here.Id, Assert.Single(injects).InjectTypeId);
        else
            Assert.Empty(injects);
    }

    /// <summary>An inject keeps its own type, which has lost a field since the export. Only a filled-in value of it matters.</summary>
    [Theory]
    [InlineData(null, HttpStatusCode.OK)]
    [InlineData("would be lost", HttpStatusCode.BadRequest)]
    public async Task UploadJson_WithAnInjectWhoseOwnTypeLostAField(string value, HttpStatusCode expected)
    {
        var actor = await Actor().WithSystemPermissions(SystemPermission.ManageCatalogs).SeedAsync();
        var here = TestData.InjectType();
        var otherType = TestData.InjectType();
        await Seed(here, otherType);
        var inject = TestData.Inject(otherType.Id);
        inject.DataValues.Add(TestData.DataValueOnInject(Guid.NewGuid(), inject.Id, value));

        var response = await UploadJson(Client(actor), ToFile(CatalogOf(new InjectTypeEntity { Id = here.Id, Name = here.Name }, inject)));

        Assert.Equal(expected, response.StatusCode);
        var injects = await ReadBack(rb => rb.Injects.Include(x => x.DataValues).ToListAsync(Ct));
        if (expected == HttpStatusCode.OK)
        {
            var stored = Assert.Single(injects);
            Assert.Equal(otherType.Id, stored.InjectTypeId);
            Assert.Empty(stored.DataValues);
        }
        else
            Assert.Empty(injects);
    }

    private static CatalogEntity CatalogOf(InjectTypeEntity injectType, InjectEntity inject)
    {
        var catalog = TestData.Catalog(injectType.Id);
        catalog.InjectType = injectType;
        catalog.CatalogInjects.Add(new CatalogInjectEntity { Id = Guid.NewGuid(), CatalogId = catalog.Id, InjectId = inject.Id, Inject = inject });
        return catalog;
    }

    private static string ToFile(CatalogEntity catalog) =>
        JsonSerializer.Serialize(catalog, new JsonSerializerOptions { ReferenceHandler = ReferenceHandler.Preserve });

    private async Task<(InjectTypeEntity InjectType, CatalogEntity Catalog)> SeedCatalog(
        bool isPublic = false)
    {
        var injectType = TestData.InjectType();
        await Seed(injectType);
        var catalog = TestData.Catalog(injectType.Id, isPublic: isPublic);
        await Seed(catalog);

        return (injectType, catalog);
    }

    private async Task<T> Get<T>(HttpClient client, string url)
    {
        var response = await client.GetAsync(url, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, Ct);
    }

    /// <remarks>
    /// See <c>InvitationEndpointTests.InvitationBody</c> for why this is a record and why it declares no
    /// audit fields: <c>ViewModels.Catalog</c> derives from <c>Base</c>, whose <c>DateCreated</c> and
    /// <c>CreatedBy</c> are non-nullable, so a body sending them null is a 400 before the controller.
    /// </remarks>
    private static CatalogBody Body(Guid injectTypeId) =>
        new() { name = $"catalog-{Guid.NewGuid()}", injectTypeId = injectTypeId };

    private record CatalogBody
    {
        public Guid id { get; init; }
        public string name { get; init; }
        public string description { get; init; }
        public Guid injectTypeId { get; init; }
        public bool isPublic { get; init; }
    }

    /// <remarks>
    /// The <c>await</c> before the <c>using</c> falls out of scope is load-bearing; see
    /// <c>OrganizationEndpointTests.UploadJson</c>.
    /// </remarks>
    private async Task<HttpResponseMessage> UploadJson(HttpClient client, string json)
    {
        using var content = new MultipartFormDataContent();

        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(json));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Add(file, "ToUpload", "catalog.json");

        return await client.PostAsync("api/catalogs/json", content, Ct);
    }
}
