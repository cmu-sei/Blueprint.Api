// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Blueprint.Api.Infrastructure.Options;

namespace Blueprint.Api.Services
{
    /// <summary>
    /// News photos from a server offering OpenAI's images/generations: the OpenAI API, Azure OpenAI, or a local server such as
    /// LocalAI for a network with no internet. The answer holds the picture itself or a link to it.
    /// </summary>
    public class OpenAiImageClient : IAiImageClient
    {
        public const string HttpClientName = "ai-image";
        // this API takes no negative prompt, so what the photo must not hold is asked for in words
        public const string Without = "The photo has no text, letters, numbers, signs, watermarks, logos, flags or insignia, and no recognizable faces.";
        // a large PNG in base64 is under 40 MB
        private const long MaxAnswerBytes = 64 * 1024 * 1024;

        private readonly IHttpClientFactory _httpClientFactory;
        private readonly AiOptions _options;
        private readonly IAiUsageRecorder _usage;

        public OpenAiImageClient(IHttpClientFactory httpClientFactory, AiOptions options, IAiUsageRecorder usage = null)
        {
            _httpClientFactory = httpClientFactory;
            _options = options;
            _usage = usage;
        }

        /// <summary>
        /// The handler of the client named <see cref="HttpClientName"/>. It follows no redirect: one would carry Azure's api-key
        /// header to whatever host it names, where only the Authorization header is dropped.
        /// </summary>
        public static HttpMessageHandler CreateHandler() => new SocketsHttpHandler { AllowAutoRedirect = false };

        public bool IsConfigured => _options.Enabled && _options.ImageModel() is { Provider: AiOptions.OpenAi, IsComplete: true };

        public async Task<string> PhotoAsync(string scene, CancellationToken ct)
        {
            if (!IsConfigured)
                throw new InvalidOperationException("The OpenAI image provider needs Ai:Image:BaseUrl and Ai:Image:ModelId.");
            var model = _options.ImageModel();
            var client = _httpClientFactory.CreateClient(HttpClientName);
            client.Timeout = TimeSpan.FromSeconds(_options.TimeoutSeconds);
            client.MaxResponseContentBufferSize = MaxAnswerBytes;
            try
            {
                return await PhotoAsync(client, model, scene, ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // the client's own timeout, which callers would otherwise take for the planner's cancel
                throw new InvalidOperationException($"The image server did not answer in {_options.TimeoutSeconds} seconds.");
            }
        }

        private async Task<string> PhotoAsync(HttpClient client, AiImageOptions model, string scene, CancellationToken ct)
        {
            var azure = !string.IsNullOrWhiteSpace(model.ApiVersion);
            // response_format is left out: OpenAI's current models do not take it, and both forms of answer are read
            var body = new JsonObject
            {
                ["prompt"] = string.Format(BedrockAiImageClient.Style, scene.Trim().TrimEnd('.')) + ". " + Without,
                ["size"] = model.Size,
                ["n"] = 1
            };
            // Azure's path names the deployment
            if (!azure)
                body["model"] = model.ModelId;
            var root = model.BaseUrl.TrimEnd('/');
            var address = azure
                ? $"{root}/openai/deployments/{Uri.EscapeDataString(model.ModelId)}/images/generations?api-version={Uri.EscapeDataString(model.ApiVersion)}"
                : root + "/images/generations";
            using var request = new HttpRequestMessage(HttpMethod.Post, address)
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrWhiteSpace(model.ApiKey))
            {
                if (azure)
                    request.Headers.Add("api-key", model.ApiKey);
                else
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", model.ApiKey);
            }
            using var response = await client.SendAsync(request, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(Failure((int)response.StatusCode, text));
            if (_usage != null)
                await _usage.RecordAsync(model.ModelId, default, 1, CancellationToken.None);

            var (base64, url) = ReadAnswer(text);
            if (base64 != null)
                return "data:image/png;base64," + base64;
            // some gateways answer a data URI as the url
            if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                return url;
            return "data:image/png;base64," + Convert.ToBase64String(await DownloadAsync(client, model, new Uri(address), url, ct));
        }

        /// <summary>The first picture of an answer, in base64 or as a link; Open WebUI answers the list without the data around it</summary>
        private static (string Base64, string Url) ReadAnswer(string text)
        {
            string base64, url;
            try
            {
                using var document = JsonDocument.Parse(text);
                var answer = document.RootElement;
                var list = answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("data", out var data) ? data : answer;
                var image = list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().FirstOrDefault() : default;
                base64 = Text(image, "b64_json");
                url = Text(image, "url");
            }
            catch (JsonException)
            {
                throw new InvalidOperationException("The image server's answer is not JSON. Check Ai:Image:BaseUrl.");
            }
            return base64 == null && url == null
                ? throw new InvalidOperationException("The image model made no photo.")
                : (base64, url);
        }

        private static async Task<byte[]> DownloadAsync(HttpClient client, AiImageOptions model, Uri server, string url, CancellationToken ct)
        {
            // a local server may answer a path of its own
            if (!Uri.TryCreate(server, url, out var address) || (address.Scheme != Uri.UriSchemeHttp && address.Scheme != Uri.UriSchemeHttps))
                throw new InvalidOperationException("The image server answered a link that cannot be read.");
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            // the key goes to the image server only, never to the storage a link points at
            var sameServer = Uri.Compare(address, server, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;
            if (sameServer && !string.IsNullOrWhiteSpace(model.ApiKey) && string.IsNullOrWhiteSpace(model.ApiVersion))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", model.ApiKey);
            using var response = await client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"The image server made a photo, but its link answered {(int)response.StatusCode}.");
            return await response.Content.ReadAsByteArrayAsync(ct);
        }

        // a declined prompt reads as the Bedrock client's does; anything else says what the server answered
        private static string Failure(int status, string text)
        {
            string code = null, message = null;
            try
            {
                using var document = JsonDocument.Parse(text);
                if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("error", out var error))
                {
                    code = Text(error, "code");
                    message = error.ValueKind == JsonValueKind.String ? error.GetString() : Text(error, "message");
                }
            }
            catch (JsonException)
            {
                // a proxy's HTML or plain text is shown as it is
            }
            // moderation_blocked, content_policy_violation, and Azure's contentFilter
            var letters = code?.Replace("_", "").ToLowerInvariant() ?? "";
            if (letters.Contains("moderation") || letters.Contains("contentpolicy") || letters.Contains("contentfilter"))
                return $"The image model made no photo ({code}).";
            var detail = message ?? text;
            return $"The image server answered {status}: {(detail.Length > 300 ? detail[..300] : detail)}";
        }

        private static string Text(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString() : null;
    }
}
