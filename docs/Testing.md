Blueprint.Api has an automated test suite in the `Blueprint.Api.Tests` project, at the repository root beside the four application projects. This document covers how the suite is built, how to run it, and the conventions to follow when adding to it.

# Testing

The suite is built on xUnit v3 and NSubstitute, and runs against a real PostgreSQL instance started in a container. It is on the Crucible API test standard in `agent-docs/api-testing/` of the workspace (shared by every Crucible API): the app-neutral half of the harness is the `Crucible.Common.Testing` package from cmu-sei/crucible-common-dotnet, which the Crucible APIs reference rather than copy, and the test-project `Directory.Build.props` and `xunit.runner.json` are the standard's copies. CI is the shared `dotnet-test.yaml` workflow in cmu-sei/Crucible-Github-Actions, called from `.github/workflows/build-and-test.yml`. These are not isolated unit tests. A typical test sends an HTTP request to the application hosted in process, through the real `Startup`, routing, model binding, authorization, claims transformer, mappings, MediatR event handlers and a real database with the real migrations, then asserts on the response, on what changed in the database and on what was broadcast. Collaborators that leave the process are substituted, and so is one in-process service: `BlueprintAppFactory` substitutes `IXApiService`. `XApiEndpointTests` drives the four xAPI routes against that substitute, for what the controller passes on (the permission verdicts, the query and the cancellation token). `XApiLiveEndpointTests` drives the same four routes, and `DataValueXApiTests` (which shares `DataValueTestsBase` with `DataValueEndpointTests`) the checkbox statements, over `XApiEnabledFactory`, which runs the real `XApiService` and lets a test read the queued row (`XApiQueuedStatements`). Its LRS endpoint is an address nothing listens on, so `GET xapi/statements`, the one route that calls the LRS, fails at once rather than leaving the machine.

# Running the tests

```bash
dotnet test
dotnet run --project Blueprint.Api.Tests -- --xunit-diagnostics on    # prints the database provider banner
```

The suite runs on Microsoft.Testing.Platform (`"test": { "runner": "Microsoft.Testing.Platform" }` in `global.json`), which xunit.v3 4 requires on the .NET 10 SDK, so test options are xUnit's own (`--filter-class`, `--filter-method`, `--xunit-diagnostics`; see `dotnet test Blueprint.Api.Tests --help`) rather than VSTest's `--filter` and `-- xUnit.…` settings. The banner is printed with `dotnet run` because `dotnet test` does not forward the test app's diagnostic messages. Under `dotnet test` use `--progress off` rather than the deprecated `--no-progress`.

Docker must be running. The suite starts and disposes its own PostgreSQL container through [Testcontainers](https://testcontainers.com/), so there is nothing to install and no local database to keep in sync. Nothing else is needed: no Keycloak, no Player, Gallery, CITE or Caster, no network access and no `appsettings.json` edit. The container starts when the first test asks for a database, so the tests that take none still run without Docker.

A single class or a single test can be run with a filter:

```bash
dotnet test --filter-class "*.MoveEndpointTests"
dotnet test --filter-method "*.MoveEndpointTests.GetByMsel_ForEveryMselRole_Is200"
```

The filters match the fully qualified name, namespace included, with `*` as a wildcard, so `*TeamEndpointTests` also selects `CardTeamEndpointTests`; the leading dot (`*.TeamEndpointTests`) keeps one class name from matching another that ends with it. Repeating an option ORs the filters.

## Site accounting checks

The workspace's shared `check-repo.js scan` builds a Roslyn site inventory and temporarily instruments
the production sites named by test documentation. It runs the claiming tests, restores every source
byte for byte and rebuilds the test project. Run the shared `api-testing/verify.sh` from the workspace
to include this check together with the suite, harness self-tests and coverage run.

# Coverage

```bash
dotnet test Blueprint.Api.Tests --results-directory TestResults/coverage \
  --coverlet --coverlet-output-format cobertura \
  --coverlet-include "[Blueprint.Api]*" --coverlet-include "[Blueprint.Api.Data]*" \
  --coverlet-exclude "[*.Migrations.PostgreSQL]*" --coverlet-exclude "[*.Tests]*" \
  --coverlet-exclude-by-file "**/.nuget/packages/**/*.cs" --coverlet-exclude-by-file "**/Migrations/**/*.cs" \
  --coverlet-exclude-by-attribute GeneratedCodeAttribute --coverlet-exclude-by-attribute CompilerGeneratedAttribute \
  --coverlet-exclude-by-attribute ExcludeFromCodeCoverageAttribute --coverlet-exclude-by-attribute Obsolete \
  --coverlet-skip-auto-props
scripts/coverage.sh                      # the same run, plus an HTML report and a ranked list of untested lines
```

Coverage comes from `coverlet.MTP`, the Microsoft.Testing.Platform form of coverlet, and is opt-in through `--coverlet`. The include filters keep the figure to `Blueprint.Api` and `Blueprint.Api.Data` (without them coverlet also instruments third-party assemblies that ship sources), and the rest exclude `Blueprint.Api.Migrations.PostgreSQL`, the test assembly, the `Crucible.Common.EntityEvents` content files, generated code and auto-implemented properties. Read cobertura totals from the root element's `lines-covered` and `lines-valid`. `Cite.Api.Client` and `Gallery.Api.Client`, the checked-in NSwag clients, compile into `Blueprint.Api` and are reported with it.

`scripts/coverage.sh` and `.github/workflows/coverage.yml` (manual dispatch) are this repository's own extras; neither is a gate. Coverage is a local diagnostic rather than a maintained statistic, so this document carries no figure that can drift from the suite.

# Build settings

The root `Directory.Build.props` sets `TreatWarningsAsErrors` for every project, and `Blueprint.Api.Tests/Directory.Build.props` (the standard's) imports it and sets the same for the test project. That is what makes the xUnit analyzers that ship with `xunit.v3` load-bearing:

- xUnit1004 - A skipped test. Raised to warning in the root `.editorconfig`, and therefore an error.
- xUnit1026 - A `[Theory]` parameter the test does not use.
- xUnit1051 - An awaited call that has a `CancellationToken` overload and was not given one. Pass `Ct`.
- xUnit2029, xUnit2031 - `Assert.Empty`/`Assert.Single` with a predicate. Materialize the sequence first.
- CS4007 - A collection expression that binds to `ReadOnlySpan<T>` across an `await`. Hoist the awaited call into a local.

Restore-time warnings stay warnings, through `WarningsNotAsErrors`: NU1901 to NU1904 are the NuGet audit (MediatR 12 is pinned deliberately, and the rest is transitive), and NU1510 names three `PackageReference`s of `Blueprint.Api` the framework already provides.

Package versions live in `Directory.Packages.props` (central package management). `Microsoft.AspNetCore.Mvc.Testing`, `Microsoft.AspNetCore.SignalR.Client` and `Testcontainers.PostgreSql` are not referenced here: they come through `Crucible.Common.Testing`, at the versions its release was built and tested with, which can be a later 10.0 patch than the application's own ASP.NET Core packages. Its EF Core and Npgsql dependencies are floors, so the test project resolves the versions `Blueprint.Api` references. The suite runs on Microsoft.Testing.Platform: `global.json` selects it for `dotnet test`, and `UseMicrosoftTestingPlatformRunner` in the project file builds the test app for it. Coverage comes from `coverlet.MTP`; `xunit.runner.visualstudio` and `Microsoft.NET.Test.Sdk` are not referenced (both VSTest only). `MainHubConnectionTests` dials the hub over a real connection, as an `Actor()`, over WebSockets, with the SignalR client the package brings.

# How the harness works

The application is hosted in process over `TestServer`, through `BlueprintAppFactory`, a `CrucibleApiFactory<Startup>` (the package's `WebApplicationFactory`, which registers the test sessions and the outbound HTTP stub, removes the hosted services, builds the host once, and sends the host's log lines to the output of the test whose request wrote them). Two base classes cover almost every test.

## DatabaseTestBase

For tests that need a database but not the application:

- `Db` - A `BlueprintContext` over a database no other test can see.
- `NewContext()` - Another context over the same database, for re-reading through a cold change tracker after a save. The caller owns it.
- `ReadBack(rb => rb.Teams.SingleAsync(...))` - the package's `DatabaseTestBase` helper (promoted from this repo): runs one query on a fresh `NewContext()` and disposes it, for a cold re-read inside an assertion.
- `Seed(params object[])` - Adds entities through `Db` and saves.
- `Ct` - The cancellation token of the running test.
- `WaitUntil(condition, what)` - Polls for an effect that arrives on a thread the test does not own.
- `Mediator` - Blueprint's own: the substituted mediator this test's contexts publish their entity events to, from the session's services.
- `Fixture` - Blueprint's own: the run-wide `DatabaseFixture`.

The others come from the package's `DatabaseTestBase<BlueprintContext>`. `BlueprintContextFactory` builds the context the way production does: both interceptors (`SanitizerInterceptor` and the entity-event interceptor), `MultipleCollectionIncludeWarning` configured to throw, and the HTML sanitizer.

## ApiTestBase

Extends the package's `ApiTestBase<BlueprintContext>`, which extends its `DatabaseTestBase<BlueprintContext>`, so it has the members above except Blueprint's `Mediator`; a request's entity events reach the real handlers. Blueprint's `ApiTestBase` declares its own `Fixture`. For tests that drive the application over HTTP:

- `Root` and `RootClient` - An actor holding every system permission, seeded before every test, and a client acting as them.
- `Actor()` - Starts describing another actor: `await Actor().WithSystemPermissions(SystemPermission.EditMsels).OnMsel(msel, MselRole.Owner).SeedAsync()`.
- `Client(actor)` - A client acting as a seeded actor. `Client()` carries no identity, so a request to an `/api/` route is a 401.
- `Hub` - The `HubRecorder<MainHub>` of this test's host (`Factory.HubRecording`), renewed for every test. `MainHubBroadcasts` reads it by group.
- `Factory` - The class's host, with the substituted sibling clients (`Factory.Cite`, `.Gallery`, `.PlayerApi`, `.PlayerVm`, `.Caster`, `.XApi`, and `.AutomationClients`, which hands out the first four as automation's service-account clients) and `OutboundHttp`.
- `ReadAsync<T>`, `AssertStatus`, `AssertProblem` - From the shared base, with the host's own JSON options.

Both fixtures arrive by constructor injection: `DatabaseFixture` from `[assembly: AssemblyFixture(...)]` in `AssemblyFixtures.cs`, and `BlueprintAppFactory` from `IClassFixture<BlueprintAppFactory>` on each hosted class.

## The factory is per class

`BlueprintAppFactory` is a class fixture, the standard's per-class variant, because hosted tests both arrange and assert on the substituted sibling API clients (`Factory.Cite.Received()` and friends). A run-wide substitute that tests assert on loses calls under load, since NSubstitute keeps its assertion state per thread and `TestServer` serves requests on the test thread pool. One host per class keeps those substitutes in the class's own scope. `ResetForTest()` clears them, and renews the hub recorder, before every test. The cost is about a second of host startup per class.

## What is real, and what is not

| Real | Substituted or removed |
| --- | --- |
| `Startup`, the MVC pipeline, routing, model binding, both global filters | The sibling API clients: CITE, Gallery, Player, Player VM, Caster, and `IXApiService` (except in `XApiEnabledFactory`) |
| Authorization, `AuthorizationClaimsTransformer`, `UserClaimsService` | `IHostedService`: every hosted service (the four background workers, `AutomationDispatcher` and `AutomationSecretUpgrader`) is removed |
| PostgreSQL, EF Core, the real migrations, both interceptors | `IHubContext<MainHub>`, replaced by the package's `HubRecorder<MainHub>` (which records a `Clients.Groups(...)` send for each group) |
| The Mapperly mappers, MediatR and the 24 event handlers | Outbound HTTP, over the package's `StubHttpClientFactory` (`Factory.OutboundHttp`) |
| The three singleton queues | Token validation, replaced by the package's `TestAuthHandler` |

- **Token validation.** The package's `TestAuthHandler` mints the identity a validated token would have produced, from `X-Test-User`. `AddTestAuthentication` installs it as the handler of `Startup`'s `Bearer` scheme, its only one, rather than under the package's `Test`, because `MainHub` carries `[Authorize(AuthenticationSchemes = "Bearer")]`: under any other name every hub request is unauthenticated. `Bearer` stays the default scheme. The factory turns on two of the handler's options: `UserFromBearer`, which reads the user from an `Authorization: Bearer <user id>` header when `X-Test-User` is absent, so `Startup`'s `?bearer=` query-string promotion is observable (`MiddlewareTests`), and `Issuer` (`TestConfiguration.Issuer`), the `iss` claim a Keycloak token carries and `XApiService` reads. The `email` claim the invitation endpoints read comes from the `X-Test-Email` header (`ClientWithEmail`), and `AuthorizationScopeTests` sends `X-Test-Scope`. The claim headers stay off, since no test sends one.
- **Permissions come from rows.** `TestActor` seeds a user, a system role with exactly the permissions named, and the MSEL, unit, team and group rows the requirement helpers read, so the real claims transformer and the real `*Requirement` helpers (`Infrastructure/Authorization/`) decide every request.
- **The database.** A request resolves the database of the test that sent it, by the `X-Test-Session` header (`AddTestDatabase<BlueprintContext>`, over the base factory's `TestSessions`). A hub invocation over a real connection does too: `MainHubConnectionTests` connects with the package's `HubConnectionFor` (a `TestServer` WebSocket client carrying the actor's and the session's headers, negotiate skipped, disposed at teardown), so the invocation runs inside the upgrade request and its headers. A context resolved outside any request (`Program.Main`'s initialization, `CompositionTests` resolving services off `Factory.Services`, a hub invocation under long polling) uses the host's own session.
- **Configuration.** The content root is `Blueprint.Api/`, so its `appsettings.json` is loaded; `TestConfiguration` overrides only the keys that break or weaken a test run (claims caching), and the factory supplies the database through `AddTestDatabase`. The environment is `Development`, so a 500 carries its message.

## The host database (step 1B)

`Program.CreateWebHostBuilder` matches neither convention `HostFactoryResolver` looks for, so `WebApplicationFactory` runs `Program.Main` on a background thread, and `Main` runs `.InitializeDatabase()` with no production switch to skip it. The factory therefore gives the host a throwaway database cloned from the template (`HostDatabaseName`), the standard's step 1B. It is never the template, since a connection held against the template breaks every later clone. The host's own context is built from the host session's services, so the seeding `Main` does in the background raises no broadcast into a test's recorder.

## Isolation

Migrations are applied once, to a template database, by the package's `PostgresTestDatabase<BlueprintContext>` that `DatabaseFixture` wraps (migrations assembly `Blueprint.Api.Migrations.PostgreSQL`). Each test gets its own database created from that template, a file-level copy. It is real isolation rather than a rolled-back transaction, which matters here: `EntityEventInterceptor` publishes on `SavedChanges` only when there is no ambient transaction, so a test wrapped in one would silence every notification the application sends.

The host is shared by every test in a class, and the tests of a class run in order. Everything registered as a singleton (the queues, `PresenceTracker`, `CompetencyFrameworkImportProgressService`) is shared within the class, so key what a test arranges and asserts on to ids it owns.

# Adding a test

1. Put the file where the code under test lives: a controller's endpoints in `Controllers/`, a service in `Services/`, an event handler in `Infrastructure/EventHandlers/`.
2. Derive from `ApiTestBase` (with `IClassFixture<BlueprintAppFactory>`) if the test sends a request, or `DatabaseTestBase` if it only needs a database. Some tests need neither.
3. Seed with the `TestData` object mothers and add a mother there if one is missing. Seed a caller with `Actor()`.
4. Name the method as a sentence, and pass `Ct` to anything awaited.
5. Assert on the database through `NewContext()`, not on the seeded objects, and on broadcasts through `Hub` keyed on a group the test owns.
6. For an endpoint, test authorization first. For every authorization call site (a controller's `AuthorizeAsync`, a service's `*Requirement.IsMet` or other check), each permission value the site reads has an allowed test whose caller holds exactly that value, never `Root`. That includes the values a requirement reads: each MSEL role it accepts, the MSEL's creator, team membership and unit membership. Each tier of a multi-tier gate has a near miss of its own: a caller holding a neighbouring permission of that tier (another system permission, another MSEL role), or the same value on another MSEL (`OnNewMsel`, `OnNewTeam`), refused by that site. An actor holding nothing is never a near miss. Where the gate is a data row rather than a permission (the invitation endpoints, a MSEL's `CreatedBy`), the denied test names the row on a line of its own: `// Data-row gate: <the row>.`
7. Most controllers here ask two system permissions and pass both to the service, which checks one tier or the other (`EditMsels` for a MSEL's row and `Manage<Thing>` for a template; `ViewMsels`, or `CreateMsels` on a template MSEL, for a read) before its MSEL role check. Each call site is a gate of its own, so each needs the allowed cases and near misses of step 6. `node agent-docs/api-testing/check-repo.js gates <repo> --app blueprint.api` (run by `verify.sh`) lists any gate without them; it must report `0 missing`. Where the check cannot link a test that does cover a gate (the owner check `ScenarioEventService.BatchDeleteAsync` runs once per id, inside a loop), the test carries `// Gate: <id>` (`// Gate: Blueprint.Api/Services/ScenarioEventService.cs#ScenarioEventService.BatchDeleteAsync`).

# Layout

The test project mirrors `Blueprint.Api`:

```
Blueprint.Api.Tests/
  Controllers/       the endpoint tests over HTTP, named after the controller (CompetencyFramework*, ScenarioEvent*,
                     and XApiEndpointTests on the substitute beside XApiLiveEndpointTests on the real service);
                     RouteAuthorizationTests holds the per-route 401/403 table
  Services/          services and background workers driven directly or through their routes
  Infrastructure/    Authorization, EventHandlers, Extensions, Filters, Identity, JsonConverters, Mappings
  Hubs/              MainHub by direct invocation (HubHarness) and over a real HubConnection
  CompositionTests.cs, MiddlewareTests.cs, AuthorizationScopeTests.cs   Startup's composition, pipeline and required token scopes (X-Test-Scope)
  Support/           the harness: Blueprint's own files, the self-tests and the extras; the rest is
                     the Crucible.Common.Testing package
```

The app-neutral parts are the `Crucible.Common.Testing` package (namespace `Crucible.Common.Testing`, imported by the project file): `CrucibleApiFactory`, the base classes, `PostgresTestDatabase`, `TestSessions` and `AddTestDatabase`, `TestAuthHandler` and `AddTestAuthentication`, `HubRecorder`, `HubHarness`, `RecordingLogger` and `StubHttpMessageHandler`. Its README describes them, and the standard's README (`agent-docs/api-testing/README.md`) the recorder rule and the isolation model. Blueprint's own files, built from the standard's templates:

- `DatabaseFixture`, `BlueprintContextFactory`, `DatabaseTestBase`, `ApiTestBase`, `TestConfiguration` - As described above.
- `BlueprintAppFactory` - The per-class host (step 1B), with the substituted sibling clients, `HubRecording` and the base's `OutboundHttp`.
- `TestActor` - `WithSystemPermissions`, `WithAllSystemPermissions`, `WithRole`, `OnMsel(msel, role)`, `OnTeam(team)`, and the near-miss steps `OnNewMsel(role)` (a role on a MSEL someone else created), `OnNewTeam()`, `InUnit(unit)`, `InUnitOf(msel)` (a unit on the MSEL with no role) and `InGroup(group)`.
- `TestData` - Object mothers, and the seeded roles (`TestData.Roles`).
- `ClaimsPrincipalBuilder`, `AuthorizationHarness` - For the tests of the authorization stack itself.

Blueprint's extras in `Support/`:

- `MainHubBroadcasts` - Reads the recorder by group and method, and names the always-joined groups.
- `SiblingApiHandler` - The transport for the `Integration*Extensions` classes, which build their own clients from `IHttpClientFactory`: the package's `StubHttpMessageHandler` with `RefusesUnmatched()`, whose route rules (`Answers`, `AnswersOnce`, `AnswersJson`, `Throws`) and `Sent` record it forwards, behind a `DelegatingHandler` that adds the concurrency controls only these tests need (`Yields`, `Holds`, `HoldsUntil`, `MaxInFlight`). `AsFactory()` hands out the package's `StubHttpClientFactory` over it.
- `CasterArrangements` - What `Factory.Caster` answers `CasterService`, which calls Caster with the caller's own token: a directory Caster shows the caller (`ShowsDirectory`), one it refuses (`RefusesDirectory`), and the client's exception for a status (`Answering`). `ServiceCollectionExtensionsTests` pins that the production registration forwards that token.
- `IntegrationServiceHarness`, `QueueWorkerHarness` - Construct a background worker with its dependencies and drive it through its real queue.
- `XApiEnabledFactory` - A factory subclass for the xAPI options `Startup` binds at construction.
- `AiEnabledFactory` - A factory subclass with AI drafting on and substitutes for the model, image, speech and Caster topology clients. `ResetForTest` does not clear them; the test class does. `LiveBedrockFactory` (in `MselBuildLiveTests`) turns AI on with the real client for the opt-in live run.
- `ClaimsCachingFactory` - A factory subclass with the claims cache on, as Blueprint ships it.
- `CompositionFactory` - Snapshots the service collection before the harness substitutes into it.
- `MselGraph`, `Tokens`, `Workbooks`, `Frameworks` - A whole exercise's rows, a real bearer token, an Open XML workbook and competency framework documents.

`DatabaseHarnessTests`, `HttpHarnessTests` and `TestActorTests` are tests of the harness itself: that two tests inserting the same `system_roles.name` do not see each other and a second insert within one test is refused, that the real migrations and naming are in force, that a request with no identity is a 401 and an actor without the permission a 403, that a request reaches the database of the test that sent it, and that each actor step produces the rows it promises. When the harness breaks, these fail instead of a hundred unrelated tests.

# Conventions

The conventions are the standard's (`agent-docs/api-testing/CONVENTIONS.md`): sentence names, no Arrange/Act/Assert comments, a real assertion over a substitute's call count, `NewContext()` disposed by its caller, and authorization tested first with near-miss denials.

Defects found while writing a test are characterized, not fixed. The test asserts the current behaviour and passes; it fails once the behaviour is corrected. The defect is not described in the code: the test carries at most a one-line `/// <summary>` of the current behaviour, and the description, the production `file:line`, the expected behaviour, the fix and the test to flip are an entry in `agent-docs/api-test-bugs/blueprint.api.md` of the workspace, outside this repository (CONVENTIONS.md section 3). `verify.sh` checks both halves.

# Common mistakes

- `Db` is not the context a request used. Re-read through `NewContext()`; `Db`'s change tracker only confirms what the test set.
- EF's change-tracker fix-up: rows seeded through `Db` stay tracked, so a filtered re-read through `Db` sees them fixed into navigations whatever the filter says. Where a test depends on a row not being tracked, seed through a `NewContext()` (`EventHandlerTests.SeedCold`).
- `ViewModels.Base` makes `DateCreated` and `CreatedBy` non-nullable, so a body record declaring them nullable sends nulls and the request is a 400 that never reaches the controller. A body that must distinguish "absent" from "null" is a `record` varied with `with`.
- Every `int` crosses the wire as a JSON string (`JsonIntegerConverter`), and `Location` headers are lowercased (`RouteOptions.LowercaseUrls`).
- Await a `MultipartFormDataContent` inside its `using`: `TestServer` reads the body inside `SendAsync`.
- A test-side query with two collection `Include`s throws, as in production. Add `.AsSplitQuery()`.
- `Arg.Any<CancellationToken>()` cannot tell a forwarded token from a dropped one. Use `Arg.Is<CancellationToken>(x => x.CanBeCanceled)`.
- A setting `Startup` reads while building needs a factory subclass (`XApiEnabledFactory`), not an arrangement.
- `CurrentHttpContext` is a process-wide static set by `app.UseHttpContext()`; keep everything that reads it in one class.
- A broadcast assertion names the group the test owns (a seeded MSEL's id) rather than asking whether anything was sent: the host serves a whole class.

# Continuous integration

`.github/workflows/build-and-test.yml` restores, builds and runs the suite for pull requests and for pushes to `main`. It is the standard's workflow with this repository's test project filled in, and `sync.sh` keeps it identical; it replaced the repository's earlier `test.yml`. The job greps the provider banner (`[Blueprint.Api.Tests] database provider: PostgreSQL`) out of the log, so a harness change cannot silently stop exercising the production database provider. There is no `services: postgres:` block, because Testcontainers starts the container itself. The TRX of the run is uploaded as `test-results`, also when the job fails. Coverage is not collected in CI.

# Follow-ups

- Contrast requests: several tests pair an allowed and a denied request in one method; splitting them into one request per test would make each failure name its case.
- Mixed casing in test method names: older files use `PascalCase_WithUnderscores` and the near-miss denials use `snake_case_sentences` (`Create_is_forbidden_for_a_viewer_of_the_msel`); pick one when the files are next touched.
