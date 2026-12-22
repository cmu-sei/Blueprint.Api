// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System.Collections.Generic;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Infrastructure.Options;
using Blueprint.Api.Services;
using Xunit;

namespace Blueprint.Api.Tests.Services;

/// <summary>A model's price is found by its id, or by the id written as an environment variable can hold it, and costs a call.</summary>
public class AiUsagePriceTests
{
    private static readonly AiPrice Sonnet = new() { InputPerMillion = 2 };

    [Theory]
    [InlineData("us.anthropic.claude-sonnet-5-5")]
    [InlineData("us_anthropic_claude_sonnet_5_5")]
    public void PriceFor_MatchesTheModelIgnoringPunctuation(string key)
    {
        var prices = new Dictionary<string, AiPrice> { [key] = Sonnet };

        Assert.Same(Sonnet, AiPricing.PriceFor(prices, "us.anthropic.claude-sonnet-5-5"));
        Assert.Null(AiPricing.PriceFor(prices, "us.anthropic.claude-haiku-5-5"));
        Assert.Null(AiPricing.PriceFor(prices, null));
    }

    /// <summary>A cost a long can hold, but that would overflow the total of a few such calls, is refused as a mistyped price.</summary>
    [Fact]
    public void CostMicros_RefusesACostNoCallCanHave()
    {
        var prices = new Dictionary<string, AiPrice> { ["m"] = new() { PerImage = 1_000_000 }, ["typo"] = new() { PerImage = 5_000_000_000_000 } };

        Assert.Equal(AiPricing.MaxCostMicros, AiPricing.CostMicros(prices, new AiUsageEntity { Model = "m", Images = 1 }));
        Assert.Throws<System.OverflowException>(() => AiPricing.CostMicros(prices, new AiUsageEntity { Model = "typo", Images = 1 }));
    }

    /// <summary>A model priced at zero is free; one with no price has no cost to know, and each kind of token has its own rate.</summary>
    [Fact]
    public void CostMicros_ChargesEachKindAndTellsAFreeModelFromAnUnpricedOne()
    {
        var prices = new Dictionary<string, AiPrice>
        {
            ["m"] = new() { InputPerMillion = 3, OutputPerMillion = 15, CacheReadPerMillion = 0.3m, CacheWritePerMillion = 3.75m },
            ["free"] = new()
        };

        // 30 + 1,500 + 300.3 + 37.5, to the nearest millionth of a dollar
        Assert.Equal(1868, AiPricing.CostMicros(prices, new AiUsageEntity { Model = "m", InputTokens = 10, OutputTokens = 100, CacheReadTokens = 1001, CacheWriteTokens = 10 }));
        Assert.Equal(0, AiPricing.CostMicros(prices, new AiUsageEntity { Model = "free", InputTokens = 1000, Images = 1 }));
        Assert.Null(AiPricing.CostMicros(prices, new AiUsageEntity { Model = "other", InputTokens = 1000 }));
    }
}
