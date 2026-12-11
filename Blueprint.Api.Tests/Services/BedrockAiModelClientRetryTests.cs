// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Amazon.BedrockRuntime;
using Blueprint.Api.Infrastructure.Options;
using Blueprint.Api.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Blueprint.Api.Tests.Services;

/// <summary><c>BedrockAiModelClient.InvokeToolAsync</c> - the asks it makes when a model declines or Bedrock refuses part of a request.</summary>
public class BedrockAiModelClientRetryTests
{
    private const string Answer = """{"stop_reason":"tool_use","content":[{"type":"tool_use","name":"submit","input":{"name":"Draft"}}]}""";
    private const string Refusal = """{"stop_reason":"refusal","stop_details":{"type":"refusal","category":"cyber"},"content":[]}""";

    /// <summary>
    /// A model that declines is asked once more on the fallback model, and that ask goes through the same handling: a
    /// fallback that refuses strict mode is asked again without it, rather than failing the call.
    /// </summary>
    [Fact]
    public async Task AFallbackThatRefusesStrictMode_IsAskedAgainWithoutIt()
    {
        var client = new Scripted(
            (_, _) => Answered(Refusal),
            (model, body) => model == "fallback" && body["tools"][0]["strict"] != null
                ? throw new AmazonBedrockRuntimeException("strict tool use is not supported by this model")
                : Answered(Answer),
            (model, body) => Answered(model == "fallback" && body["tools"][0]["strict"] == null ? Answer : Refusal));

        var input = await client.InvokeToolAsync(new AiTaskModel { ModelId = "primary", FallbackModelId = "fallback", Region = "us-east-1", MaxTokens = 100 },
            "system", "prompt", "submit", "Submit", new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }, CancellationToken.None);

        Assert.Equal("Draft", input.GetProperty("name").GetString());
        Assert.Equal(["primary", "fallback", "fallback"], client.Models);
    }

    /// <summary>A fallback that declines too is not asked again and again: the refusal is reported.</summary>
    [Fact]
    public async Task AFallbackThatDeclines_IsNotAskedTwice()
    {
        var client = new Scripted((_, _) => Answered(Refusal), (_, _) => Answered(Refusal), (_, _) => Answered(Refusal));

        await Assert.ThrowsAsync<System.InvalidOperationException>(() => client.InvokeToolAsync(
            new AiTaskModel { ModelId = "primary", FallbackModelId = "fallback", Region = "us-east-1", MaxTokens = 100 },
            "system", "prompt", "submit", "Submit", new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }, CancellationToken.None));
        Assert.Equal(["primary", "fallback"], client.Models);
    }

    private static Task<JsonElement> Answered(string json) => Task.FromResult(JsonDocument.Parse(json).RootElement.Clone());

    private sealed class Scripted(params System.Func<string, JsonObject, Task<JsonElement>>[] asks)
        : BedrockAiModelClient(new AiOptions { Enabled = true }, NullLogger<BedrockAiModelClient>.Instance, Substitute.For<IAiUsageRecorder>(), Substitute.For<IAiProgress>())
    {
        public List<string> Models { get; } = new();

        protected override Task<JsonElement> SendAsync(AmazonBedrockRuntimeClient client, string modelId, JsonObject body, string toolName, CancellationToken ct)
        {
            Models.Add(modelId);
            return asks[Models.Count - 1](modelId, body);
        }
    }
}
