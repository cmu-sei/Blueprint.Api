// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

using System;
using System.Collections.Generic;
using System.Linq;
using Blueprint.Api.Data.Models;
using Blueprint.Api.Infrastructure.Options;

namespace Blueprint.Api.Services
{
    /// <summary>What a call to an AI model is estimated to cost, from the Ai:Prices setting</summary>
    public static class AiPricing
    {
        /// <summary>
        /// The most one call is taken to cost, $1,000,000. More is a mistyped price, and a stored cost near what a long holds
        /// would overflow every total it is part of, long after the price was put right.
        /// </summary>
        public const long MaxCostMicros = 1_000_000_000_000;

        /// <summary>
        /// A model's price. Environment variable names can't hold a model id's dots or hyphens, so a price keyed
        /// us_anthropic_claude_sonnet_5_5 is the price of us.anthropic.claude-sonnet-5-5.
        /// </summary>
        public static AiPrice PriceFor(IReadOnlyDictionary<string, AiPrice> prices, string model)
        {
            if (string.IsNullOrEmpty(model) || prices == null)
                return null;
            if (prices.TryGetValue(model, out var price))
                return price;
            static string Letters(string s) => new string(s.Where(char.IsLetterOrDigit).ToArray());
            var key = Letters(model);
            return prices.FirstOrDefault(p => Letters(p.Key).Equals(key, StringComparison.OrdinalIgnoreCase)).Value;
        }

        /// <summary>
        /// The call's estimated cost in millionths of a US dollar, to the nearest one; null when its model has no price, which
        /// is not the same as a model priced at zero.
        /// </summary>
        /// <exception cref="OverflowException">The price makes the call cost less than nothing or more than <see cref="MaxCostMicros"/></exception>
        public static long? CostMicros(IReadOnlyDictionary<string, AiPrice> prices, AiUsageEntity call)
        {
            if (PriceFor(prices, call.Model) is not AiPrice price)
                return null;
            // dollars per million tokens, or characters, is millionths of a dollar for each one
            var micros = call.Operation == AiUsageRecorder.Audio
                // a speech request's input is the characters it voiced
                ? call.InputTokens * price.PerMillionCharacters
                : call.InputTokens * price.InputPerMillion
                    + call.OutputTokens * price.OutputPerMillion
                    + call.CacheReadTokens * price.CacheReadPerMillion
                    + call.CacheWriteTokens * price.CacheWritePerMillion
                    + call.Images * price.PerImage * 1_000_000m;
            if (micros < 0 || micros > MaxCostMicros)
                throw new OverflowException($"The call would cost {micros} millionths of a dollar, which no call can.");
            return (long)Math.Round(micros);
        }
    }
}
