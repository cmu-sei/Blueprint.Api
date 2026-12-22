// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using Blueprint.Api.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit.Sdk;

namespace Blueprint.Api.Tests.Support;

/// <summary>
/// A host with xAPI turned on and the <em>real</em> <c>XApiService</c> behind
/// <c>XApiController</c>, so a request can be followed all the way to the row it queues.
/// </summary>
/// <remarks>
/// <para>
/// This is the suite's first <see cref="BlueprintAppFactory"/> subclass, and it exists because both
/// things it changes are decided before a test can reach them.
/// <c>XApiOptions</c> is bound from configuration in <c>Startup.ConfigureServices</c>, so turning the
/// feature on means a <c>UseSetting</c> rather than an arrangement; and the standard factory substitutes
/// <c>IXApiService</c>, which is the right default for the other 40 controllers - none of them should
/// reach an LRS - but leaves nothing to assert here beyond the controller's forwarding. Subclass rather
/// than a flag on <see cref="BlueprintAppFactory"/>: a second host costs about a second, and the
/// alternative is a fixture whose behaviour depends on which test ran first.
/// </para>
/// <para>
/// The LRS is reached through <c>IHttpClientFactory</c>, so a query goes to the base factory's
/// <c>OutboundHttp</c>, where a test arranges the answer; <see cref="UnreachableLrs"/> is only the address it
/// is sent to. Only <c>GetStatementsAsync</c> makes one: everything else hands its statement
/// to <c>XApiQueueService</c>, and the background service that would drain the queue is removed with the
/// rest of the hosted services by the base factory.
/// </para>
/// <para>
/// <c>ConfigureTestServices</c> callbacks run in the order they are registered, so calling
/// <c>base.ConfigureWebHost</c> first and replacing afterwards is what makes the real service win. The
/// substitute on <see cref="BlueprintAppFactory.XApi"/> is still there and still reset between tests;
/// nothing resolves it.
/// </para>
/// </remarks>
public class XApiEnabledFactory(DatabaseFixture database, IMessageSink diagnostics) : BlueprintAppFactory(database, diagnostics)
{
    /// <summary>An LRS address nothing is listening on.</summary>
    public const string UnreachableLrs = "http://127.0.0.1:1/xapi";

    /// <summary>
    /// Ends in a slash, so a test can build an expected id by appending to it. The option takes either form.
    /// </summary>
    public const string ApiUrl = "https://blueprint.test/api/";

    /// <summary>
    /// The UI's base url. Both this and <see cref="ApiUrl"/> must be absolute, or no statement is recorded.
    /// </summary>
    public const string UiUrl = "https://blueprint.test";

    public const string Platform = "Blueprint";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);

        // Reading and sending want the flag and the username; recording wants the two base urls as well.
        builder.UseSetting("XApiOptions:Enabled", "true");
        builder.UseSetting("XApiOptions:Username", "lrs-user");
        builder.UseSetting("XApiOptions:Password", "lrs-password");
        builder.UseSetting("XApiOptions:Endpoint", UnreachableLrs);
        builder.UseSetting("XApiOptions:ApiUrl", ApiUrl);
        builder.UseSetting("XApiOptions:UiUrl", UiUrl);
        builder.UseSetting("XApiOptions:Platform", Platform);
        // IssuerUrl stays empty, as appsettings.json ships it, so the actor's account homePage is built
        // from the token's own iss claim - TestConfiguration.Issuer.

        builder.ConfigureTestServices(services =>
            services.Replace(ServiceDescriptor.Scoped<IXApiService, XApiService>()));
    }
}
