// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

// The per-class factory variant. App-specific: the sibling API clients and IXApiService substituted;
// Development rather than Production; the test handler installed as Bearer; the hub recording renewed per
// test; outside a request the context falls back to the host's own database, also after start-up, because
// CompositionTests resolve every service off Factory.Services.

using System;
using System.Threading.Tasks;
using Blueprint.Api.Data;
using Blueprint.Api.Hubs;
using Blueprint.Api.Services;
using Caster.Api.Client;
using Cite.Api.Client;
using Gallery.Api.Client;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute.ClearExtensions;
using Player.Api.Client;
using Xunit.Sdk;

namespace Blueprint.Api.Tests.Support;

/// <summary>
/// Hosts <c>Blueprint.Api</c> in process, once per test class, with the sibling-API clients substituted.
/// Everything between the HTTP request and the sibling Crucible APIs is the production wiring: routing,
/// model binding, the MVC-wide authorization filter, the claims transformer, the controllers, the services,
/// the static requirement helpers, the mappings, MediatR, the entity-event interceptor and EF Core against real
/// PostgreSQL.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why per class.</b> Tests arrange return values on and assert <c>Received()</c> against
/// <see cref="Cite"/>, <see cref="Gallery"/>, <see cref="PlayerApi"/>,
/// <see cref="PlayerVm"/>, <see cref="Caster"/> and <see cref="XApi"/>. NSubstitute keeps its assertion state per thread, so substitutes shared by test classes
/// running in parallel would lose calls; one class's tests run one after another, so a class fixture is safe.
/// <see cref="ResetForTest"/>, called by <see cref="ApiTestBase"/> before each test, clears them and renews
/// <see cref="HubRecording"/>. Each test class declares
/// <c>XTests(DatabaseFixture fixture, BlueprintAppFactory factory) : ApiTestBase(fixture, factory), IClassFixture&lt;BlueprintAppFactory&gt;</c>.
/// </para>
/// <para>
/// <b>The substitutes.</b> The production registrations of the four clients build their own HttpClient from
/// <c>ClientSettings:*ApiUrl</c> and a bearer token lifted off the current request. <see cref="XApi"/> is
/// substituted for observability: <c>XApiOptions:Enabled</c> ships false, so the real service returns early
/// from every method, and the substitute answers <c>IsConfigured()</c> with false as the real one does.
/// <c>XApiEnabledFactory</c> puts the real service back.
/// </para>
/// <para>
/// <b>The database gate (step 1B).</b> <c>Program.Main</c> has no switch that skips
/// <c>InitializeDatabase</c>, so the host gets a throwaway database of its own, cloned from the migrated
/// template, for <c>Main</c> to migrate (a no-op) and seed, on a background thread, while tests run. Requests
/// reach the database of the test that sent them (<c>AddTestDatabase</c>). A context resolved outside any
/// request (that seeding, and the composition tests, which resolve every service off <c>Factory.Services</c>)
/// gets the host's database rather than an exception, and publishes its entity events to the host session's
/// own substituted mediator, so the seed never reaches a test's hub recording. No request ever reaches the
/// host's database, which <c>HttpHarnessTests</c> pins.
/// </para>
/// <para>
/// <b>Development</b>, not Production: <c>JsonExceptionFilter</c> answers controller exceptions in either,
/// and in Development it puts the exception message in the 500 body, which is what a test reads.
/// </para>
/// <para>
/// <b>The Bearer scheme.</b> <c>MainHub</c> carries <c>[Authorize(AuthenticationSchemes = "Bearer")]</c>, and
/// Bearer is <c>Startup</c>'s only scheme, so the test handler takes over that scheme and stays the default.
/// It mints the <c>iss</c> claim (<see cref="TestConfiguration.Issuer"/>) and reads the user from
/// <c>Authorization: Bearer &lt;id&gt;</c> too.
/// </para>
/// <para>
/// The base, <see cref="CrucibleApiFactory{TEntryPoint}"/>, removes every hosted service:
/// <c>XApiBackgroundService</c>, <c>IntegrationService</c>, <c>JoinService</c> and
/// <c>AddApplicationService</c> each start a loop over a blocking queue and dial the identity provider and
/// the sibling APIs, <c>AutomationDispatcher</c> polls the database and runs automation tasks, which
/// <c>AutomationEngineTests</c> drive directly, and <c>AutomationSecretUpgrader</c> rewrites stored secrets
/// once at start-up. The singleton queues behind them stay real, so a request-path test asserts that work
/// was enqueued; the workers are driven directly by <c>IntegrationServiceHarness</c> and
/// <c>QueueWorkerHarness</c>. It also answers every outbound request from <c>OutboundHttp</c>, builds the
/// host once, and sends the host's log lines to the output of the test whose request wrote them.
/// </para>
/// <para>
/// One limitation of a host per class: <c>CurrentHttpContext</c> holds a process-wide static
/// <c>IHttpContextAccessor</c> set by <c>app.UseHttpContext()</c>, so the last host to start wins it.
/// <c>ICompetencyFrameworkImportProgressService</c> is a singleton by design, shared by the tests of a class;
/// key those tests on an id no other test uses.
/// </para>
/// </remarks>
public class BlueprintAppFactory(DatabaseFixture database, IMessageSink diagnostics)
    : CrucibleApiFactory<Startup>(diagnostics), IAsyncLifetime
{
    private ITestDatabaseSession<BlueprintContext> _hostSession;

    /// <summary>CITE, as <c>CiteService</c> and the MSEL integration paths consume it.</summary>
    public ICiteApiClient Cite { get; } = Substitute.For<ICiteApiClient>();

    /// <summary>Gallery, reached by the MSEL integration paths.</summary>
    public IGalleryApiClient Gallery { get; } = Substitute.For<IGalleryApiClient>();

    /// <summary>
    /// Player. The production registration returns <c>null</c> when there is no <c>HttpContext</c>.
    /// </summary>
    public IPlayerApiClient PlayerApi { get; } = Substitute.For<IPlayerApiClient>();

    /// <summary>
    /// Caster, as <c>CasterService</c> and <c>IntegrationNameService</c> consume it with the caller's own token.
    /// The push and pull build their own client as the service account, over <c>OutboundHttp</c>.
    /// </summary>
    public ICasterApiClient Caster { get; } = Substitute.For<ICasterApiClient>();

    /// <summary>The Player VM API, as automation tasks reach it through <see cref="AutomationClients"/>.</summary>
    public Player.Vm.Api.IPlayerVmApiClient PlayerVm { get; } = Substitute.For<Player.Vm.Api.IPlayerVmApiClient>();

    /// <summary>
    /// The service account's clients automation uses: it hands out <see cref="Cite"/>, <see cref="Gallery"/>,
    /// <see cref="PlayerApi"/> and <see cref="PlayerVm"/>, so a test arranges and asserts on those.
    /// </summary>
    public Blueprint.Api.Automation.IAutomationClientFactory AutomationClients { get; } =
        Substitute.For<Blueprint.Api.Automation.IAutomationClientFactory>();

    /// <summary>The xAPI statement seam. <c>IsConfigured()</c> answers false unless a test says otherwise.</summary>
    public IXApiService XApi { get; } = Substitute.For<IXApiService>();

    /// <summary>
    /// What the application broadcast through <c>MainHub</c> during the current test, per audience.
    /// Blueprint's notifications flow SaveChanges, EntityEventInterceptor, MediatR, an <c>EventHandlers</c>
    /// handler, <c>IHubContext&lt;MainHub&gt;</c>, so this records the far end of the real pipeline. Renewed
    /// by <see cref="ResetForTest"/>, which is why it is this factory's own rather than the base's
    /// <c>Hub&lt;MainHub&gt;()</c>: the base keeps one recording for the host's life, and the groups every
    /// question reads (<see cref="MainHubBroadcasts.AlwaysRead"/>) would carry the class's earlier tests.
    /// </summary>
    public HubRecorder<MainHub> HubRecording { get; private set; } = new();

    /// <summary>
    /// Refused: the base's recorders are not wired into this host, so one would record nothing and a test
    /// asserting that nothing was broadcast would pass without checking. Read <see cref="HubRecording"/>.
    /// </summary>
    public new HubRecorder<THub> Hub<THub>() where THub : Hub =>
        throw new InvalidOperationException(
            $"BlueprintAppFactory records MainHub in {nameof(HubRecording)}, renewed per test; the base's Hub<T>() is not wired into this host.");

    /// <summary>The database the host itself owns, for the harness's own tests.</summary>
    internal string HostDatabaseName => _hostSession.DatabaseName;

    /// <remarks>
    /// xUnit initializes a class fixture before constructing the test class, and <c>WebApplicationFactory</c>
    /// builds the host on first use, so the database exists by the time <see cref="ConfigureWebHost"/> reads
    /// its connection string.
    /// </remarks>
    public async ValueTask InitializeAsync() => _hostSession = await database.BeginSessionAsync();

    /// <summary>
    /// Clears the substitutes and starts a new hub recording. Called before each test: one class's tests
    /// share the host, and run one after another.
    /// </summary>
    internal void ResetForTest()
    {
        HubRecording = new();
        Cite.ClearSubstitute();
        Gallery.ClearSubstitute();
        PlayerApi.ClearSubstitute();
        Caster.ClearSubstitute();
        XApi.ClearSubstitute();
        PlayerVm.ClearSubstitute();
        AutomationClients.ClearSubstitute();
        ArrangeAutomationClients();
    }

    private void ArrangeAutomationClients()
    {
        AutomationClients.CiteAsync(Arg.Any<System.Threading.CancellationToken>()).Returns(Cite);
        AutomationClients.GalleryAsync(Arg.Any<System.Threading.CancellationToken>()).Returns(Gallery);
        AutomationClients.PlayerAsync(Arg.Any<System.Threading.CancellationToken>()).Returns(PlayerApi);
        AutomationClients.PlayerVmAsync(Arg.Any<System.Threading.CancellationToken>()).Returns(PlayerVm);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // First: registers the test sessions, the outbound HTTP stub and removes the hosted services.
        base.ConfigureWebHost(builder);

        builder.UseEnvironment("Development");
        builder.UseSetting("Database:Provider", "PostgreSQL");
        builder.UseSetting("ConnectionStrings:PostgreSQL", _hostSession.ConnectionString);

        builder.ConfigureAppConfiguration(configuration =>
            configuration.AddInMemoryCollection(TestConfiguration.Values));

        builder.ConfigureTestServices(services =>
        {
            services.AddTestAuthentication(options =>
            {
                options.Schemes.Clear();
                options.Schemes.Add(JwtBearerDefaults.AuthenticationScheme);

                // XApiService.EnsureAgentInitialized reads the caller's iss claim with First, so an
                // xAPI-enabled host needs it on every authenticated request.
                options.Issuer = TestConfiguration.Issuer;

                // Startup.Configure promotes a ?bearer= query parameter into Authorization: Bearer <token>;
                // reading the user from that header is what lets MiddlewareTests observe the promotion.
                // Every other test addresses itself with X-Test-User, which wins.
                options.UserFromBearer = true;
            });

            // Outside a request, the host's own database, over the host session's own services: Main's
            // InitializeDatabase seeds it on a background thread, and its entity events then go to that
            // session's substituted mediator rather than to the real handlers and a test's hub recording.
            // Also after start-up, unlike a run-wide factory: CompositionTests resolve every service off
            // Factory.Services, outside any request.
            services.AddTestDatabase<BlueprintContext>(() => _hostSession);

            services.Replace(ServiceDescriptor.Singleton(Cite));
            services.Replace(ServiceDescriptor.Singleton(Gallery));
            services.Replace(ServiceDescriptor.Singleton(PlayerApi));
            services.Replace(ServiceDescriptor.Singleton(Caster));
            services.Replace(ServiceDescriptor.Singleton(XApi));
            ArrangeAutomationClients();
            services.Replace(ServiceDescriptor.Singleton(AutomationClients));

            // Transient over the current recording, so ResetForTest takes effect for every handler resolved
            // afterwards. SignalR's own registration is an open generic, which a closed one outranks.
            services.AddTransient<IHubContext<MainHub>>(_ => HubRecording);
        });
    }

    public override async ValueTask DisposeAsync()
    {
        // The host first: it holds pooled connections to the database the session is about to drop.
        await base.DisposeAsync();

        if (_hostSession is not null)
        {
            await _hostSession.DisposeAsync();
        }
    }
}
