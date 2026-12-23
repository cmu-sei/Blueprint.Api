// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using Blueprint.Api.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Xunit.Sdk;

namespace Blueprint.Api.Tests.Support;

/// <summary>
/// A host with AI drafting turned on and <see cref="Model"/>, <see cref="Images"/> and <see cref="Speech"/> answering for Bedrock and Polly, so a request can be
/// followed to the prompt it sends and back to what the planner is shown.
/// </summary>
/// <remarks>
/// <c>AiOptions</c> is bound from configuration in <c>Startup.ConfigureServices</c>, so turning it on is a
/// <c>UseSetting</c>, as in <see cref="XApiEnabledFactory"/>. The substitute is not cleared by
/// <c>ResetForTest</c>; the test class clears it.
/// </remarks>
public class AiEnabledFactory(DatabaseFixture database, IMessageSink diagnostics) : BlueprintAppFactory(database, diagnostics)
{
    public IAiModelClient Model { get; } = Substitute.For<IAiModelClient>();

    /// <summary>Answers for the Bedrock image model; not configured unless a test says so</summary>
    public IAiImageClient Images { get; } = Substitute.For<IAiImageClient>();

    /// <summary>Answers for the speech provider; not configured unless a test says so</summary>
    public IAiSpeechClient Speech { get; } = Substitute.For<IAiSpeechClient>();

    /// <summary>Answers for a Caster workspace's topology, which the AI build reads its hosts from; returns null unless a test says otherwise</summary>
    public ICasterRangeClient CasterTopology { get; } = Substitute.For<ICasterRangeClient>();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);

        builder.UseSetting("Ai:Enabled", "true");
        builder.UseSetting("Ai:ModelId", "test-model");
        // a price for the test model, so usage can be costed; the image model has a per-image price
        builder.UseSetting("Ai:Prices:test-model:InputPerMillion", "2");
        builder.UseSetting("Ai:Prices:test-model:OutputPerMillion", "10");
        builder.UseSetting("Ai:Prices:test-model:CacheReadPerMillion", "1");
        builder.UseSetting("Ai:Prices:test-model:CacheWritePerMillion", "4");
        builder.UseSetting("Ai:Prices:test-image:PerImage", "0.04");
        // a mistyped price, too large for the cost of a call to be held
        builder.UseSetting("Ai:Prices:overflow-model:InputPerMillion", "10000000000000000000000");
        // Polly's neural voices, keyed as an environment variable writes the id
        builder.UseSetting("Ai:Prices:polly_neural:PerMillionCharacters", "16");

        builder.ConfigureTestServices(services =>
        {
            services.Replace(ServiceDescriptor.Singleton(Model));
            services.Replace(ServiceDescriptor.Singleton(Images));
            services.Replace(ServiceDescriptor.Singleton(Speech));
            services.Replace(ServiceDescriptor.Singleton(CasterTopology));
        });
    }
}
