// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Blueprint.Api.Automation
{
    /// <summary>
    /// The text a result or a start records for an exception. The generated clients of Player, Player VM, CITE and
    /// Gallery report a refusal as "Problem response / Status: 400 / Response:", and keep the API's own explanation in
    /// the problem details they parsed from the response. That explanation is what a facilitator needs, so it is used
    /// in place of the client's message: the problem's title, its detail, and any validation errors, then the status.
    /// </summary>
    public static class AutomationErrors
    {
        public static string Describe(Exception ex) => ex switch
        {
            Player.Vm.Api.ApiException<Player.Vm.Api.ProblemDetails> e =>
                Problem(e.StatusCode, e.Result?.Title, e.Result?.Detail, e.Result?.AdditionalProperties) ?? e.Message,
            Player.Api.Client.ApiException<Player.Api.Client.ProblemDetails> e =>
                Problem(e.StatusCode, e.Result?.Title, e.Result?.Detail, e.Result?.AdditionalProperties) ?? e.Message,
            Cite.Api.Client.ApiException<Cite.Api.Client.ProblemDetails> e =>
                Problem(e.StatusCode, e.Result?.Title, e.Result?.Detail, e.Result?.AdditionalProperties) ?? e.Message,
            Gallery.Api.Client.ApiException<Gallery.Api.Client.ProblemDetails> e =>
                Problem(e.StatusCode, e.Result?.Title, e.Result?.Detail, e.Result?.AdditionalProperties) ?? e.Message,
            null => string.Empty,
            _ => ex.Message,
        };

        /// <summary>
        /// A problem's title, detail and validation errors, each once and in that order, with the status; null when it
        /// says nothing, so the client's own message is kept.
        /// </summary>
        internal static string Problem(int status, string title, string detail, IDictionary<string, object> extensions)
        {
            var parts = new List<string>();
            void Add(string text)
            {
                text = text?.Trim();
                if (!string.IsNullOrEmpty(text) && !parts.Contains(text))
                    parts.Add(text);
            }
            Add(title);
            Add(detail);
            if (extensions != null && extensions.TryGetValue("errors", out var errors))
                foreach (var error in ValidationErrors(errors))
                    Add(error);
            if (parts.Count == 0)
                return null;
            var text = parts[0];
            foreach (var part in parts.Skip(1))
                text += (EndsSentence(text) ? " " : ": ") + part;
            return $"{text} (status {status})";
        }

        private static bool EndsSentence(string text) => text.Length > 0 && ".!?:".Contains(text[^1]);

        /// <summary>
        /// ASP.NET's validation problem lists its errors by field, as <c>{"Name": ["The Name field is required."]}</c>.
        /// The clients parse it with their own JSON library, so it is read back from its JSON text.
        /// </summary>
        private static IEnumerable<string> ValidationErrors(object errors)
        {
            var json = errors?.ToString();
            if (string.IsNullOrWhiteSpace(json))
                yield break;
            JsonNode node;
            try
            {
                node = JsonNode.Parse(json);
            }
            catch (JsonException)
            {
                node = null;
            }
            if (node is not JsonObject fields)
            {
                yield return json;
                yield break;
            }
            foreach (var (field, messages) in fields)
            {
                var text = messages is JsonArray list
                    ? string.Join(" ", list.Select(m => m?.ToString()).Where(m => !string.IsNullOrWhiteSpace(m)))
                    : messages?.ToString();
                if (string.IsNullOrWhiteSpace(text))
                    continue;
                yield return string.IsNullOrEmpty(field) ? text : $"{field}: {text}";
            }
        }
    }
}
