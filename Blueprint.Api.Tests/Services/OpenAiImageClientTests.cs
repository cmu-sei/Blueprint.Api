// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Blueprint.Api.Infrastructure.Options;
using Blueprint.Api.Services;
using Blueprint.Api.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using SkiaSharp;
using Xunit;

namespace Blueprint.Api.Tests.Services;

/// <summary>
/// <c>OpenAiImageClient</c> and <c>AiImageRouter</c> - photos from a server offering OpenAI's images/generations, and which
/// provider the settings choose. The server is a handler in the test.
/// </summary>
public class OpenAiImageClientTests
{
    private static readonly byte[] Png = TestPhoto.Bytes(1536, 1024, SKEncodedImageFormat.Png);
    private readonly IAiUsageRecorder _usage = Substitute.For<IAiUsageRecorder>();
    private readonly AiImageTurns _turns = new();

    [Fact]
    public async Task Photo_PostsTheSceneAndReadsTheBase64Answer()
    {
        var (client, handler) = Client(_ => Json(new { data = new[] { new { b64_json = Convert.ToBase64String(Png) } } }));

        var photo = await client.PhotoAsync("Crews restore a substation.", TestContext.Current.CancellationToken);

        AssertKeptPhoto(photo);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(("http://images.local/v1/images/generations", "Bearer sk-local", null), (request.Uri, request.Authorization, request.ApiKey));
        var body = JsonDocument.Parse(request.Body).RootElement;
        Assert.Equal(("flux", "1536x1024", 1), (body.GetProperty("model").GetString(), body.GetProperty("size").GetString(), body.GetProperty("n").GetInt32()));
        Assert.Contains("Crews restore a substation, natural light", body.GetProperty("prompt").GetString());
        Assert.Contains("no text", body.GetProperty("prompt").GetString());
        // OpenAI's current models do not take it
        Assert.False(body.TryGetProperty("response_format", out _));
        await _usage.Received(1).RecordAsync("flux", Arg.Any<JsonElement>(), 1, Arg.Any<CancellationToken>());
    }

    /// <summary>A link is followed with the key only where it points back at the image server.</summary>
    [Theory]
    [InlineData("http://images.local/generated/1.png", "http://images.local/generated/1.png", "Bearer sk-local")]
    [InlineData("/api/v1/files/1/content", "http://images.local/api/v1/files/1/content", "Bearer sk-local")]
    [InlineData("https://storage.example.com/1.png?sig=a%2Fb", "https://storage.example.com/1.png?sig=a%2Fb", null)]
    [InlineData("http://images.local:9000/1.png", "http://images.local:9000/1.png", null)]
    public async Task Photo_OfAnAnswerWithALink_DownloadsIt(string url, string downloaded, string authorization)
    {
        var (client, handler) = Client(r => r.Method == HttpMethod.Post
            ? Json(new { data = new[] { new { url } } })
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Png) });

        AssertKeptPhoto(await client.PhotoAsync("A flooded street", TestContext.Current.CancellationToken));

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal((downloaded, authorization, null), (handler.Requests[1].Uri, handler.Requests[1].Authorization, handler.Requests[1].ApiKey));
    }

    /// <summary>Open WebUI answers the list itself, and some gateways a data URI as the link.</summary>
    [Fact]
    public async Task Photo_OfABareListWithADataUri_ReadsIt()
    {
        var (client, handler) = Client(_ => Json(new[] { new { url = "data:image/png;base64," + Convert.ToBase64String(Png) } }));

        AssertKeptPhoto(await client.PhotoAsync("A flooded street", TestContext.Current.CancellationToken));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Photo_FromAzure_UsesTheDeploymentPathAndApiKeyHeader()
    {
        var (client, handler) = Client(_ => Json(new { data = new[] { new { b64_json = Convert.ToBase64String(Png) } } }), i =>
        {
            i.BaseUrl = "https://sei.openai.azure.com/";
            i.ModelId = "news-photos";
            i.ApiVersion = "2025-04-01-preview";
        });

        AssertKeptPhoto(await client.PhotoAsync("A flooded street", TestContext.Current.CancellationToken));

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://sei.openai.azure.com/openai/deployments/news-photos/images/generations?api-version=2025-04-01-preview", request.Uri);
        Assert.Equal((null, "sk-local"), (request.Authorization, request.ApiKey));
        Assert.False(JsonDocument.Parse(request.Body).RootElement.TryGetProperty("model", out _));
        await _usage.Received(1).RecordAsync("news-photos", Arg.Any<JsonElement>(), 1, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(400, """{"error":{"code":"moderation_blocked","message":"Rejected by the safety system."}}""", "The image model made no photo (moderation_blocked).")]
    [InlineData(400, """{"error":{"code":"content_policy_violation","message":"Blocked."}}""", "The image model made no photo (content_policy_violation).")]
    [InlineData(400, """{"error":{"code":"contentFilter","message":"Blocked."}}""", "The image model made no photo (contentFilter).")]
    [InlineData(500, """{"error":{"code":500,"message":"out of memory"}}""", "The image server answered 500: out of memory")]
    [InlineData(404, """{"error":"model not found"}""", "The image server answered 404: model not found")]
    [InlineData(400, """{"error":{"message":"key sk-local cannot use flux"}}""", "The image server answered 400: key *** cannot use flux")]
    [InlineData(401, """{"error":{"message":"Incorrect API key provided: sk-local"}}""", "The image server refused the key (401). Check Ai:Image:ApiKey.")]
    [InlineData(429, """{"error":{"code":"insufficient_quota","message":"You exceeded your quota."}}""", "The image server answered 429: You exceeded your quota.")]
    [InlineData(400, """{"error":{"message":"key sk\u002dlocal cannot use flux"}}""", "The image server answered 400: key *** cannot use flux")]
    [InlineData(400, """{"detail":"Image generation is off"}""", "The image server answered 400: Image generation is off")]
    [InlineData(502, "Bad Gateway", "The image server answered 502.")]
    [InlineData(400, """{"error":{"code":"contentFilter sk-local","message":"Blocked."}}""", "The image model made no photo (contentFilter ***).")]
    public async Task Photo_WhenTheServerDeclinesOrFails_SaysWhy(int status, string answer, string message)
    {
        var (client, handler) = Client(_ => new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(answer) });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.PhotoAsync("A flooded street", TestContext.Current.CancellationToken));

        Assert.Equal(message, error.Message);
        Assert.Single(handler.Requests);
        await _usage.DidNotReceive().RecordAsync(Arg.Any<string>(), Arg.Any<JsonElement>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("""{"data":[]}""", "The image model made no photo.")]
    [InlineData("""{"data":[{"url":""}]}""", "The image model made no photo.")]
    [InlineData("<html>Sign in</html>", "The image server's answer is not JSON. Check Ai:Image:BaseUrl.")]
    [InlineData("""{"data":[{"url":"file:///etc/passwd"}]}""", "The image server answered a link that cannot be read.")]
    public async Task Photo_OfAnAnswerWithoutOne_SaysSo(string answer, string message)
    {
        var (client, handler) = Client(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer) });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.PhotoAsync("A flooded street", TestContext.Current.CancellationToken));

        Assert.Equal(message, error.Message);
        Assert.Single(handler.Requests);
        // only a photo that was made is counted, even where its link cannot be read
        await _usage.Received(answer.Contains("file:") ? 1 : 0).RecordAsync(Arg.Any<string>(), Arg.Any<JsonElement>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    /// <summary>A link may redirect to storage, which never gets the key; one that goes on redirecting is given up on.</summary>
    [Fact]
    public async Task Photo_OfALinkThatRedirects_FollowsItWithoutTheKey()
    {
        static HttpResponseMessage To(string url) => new(HttpStatusCode.Found) { Headers = { Location = new Uri(url, UriKind.RelativeOrAbsolute) } };
        var (client, handler) = Client(r => r.Method == HttpMethod.Post ? Json(new { data = new[] { new { url = "/short/1" } } })
            : r.RequestUri.Host == "images.local" ? To("https://storage.example.com/1.png")
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Png) });

        AssertKeptPhoto(await client.PhotoAsync("A flooded street", TestContext.Current.CancellationToken));

        Assert.Equal([("http://images.local/short/1", "Bearer sk-local"), ("https://storage.example.com/1.png", null)],
            handler.Requests.Skip(1).Select(r => (r.Uri, r.Authorization)));

        var (looping, loopHandler) = Client(r => r.Method == HttpMethod.Post ? Json(new { data = new[] { new { url = "/short/1" } } }) : To("/short/1"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => looping.PhotoAsync("A flooded street", TestContext.Current.CancellationToken));
        Assert.Equal("The image server made a photo, but its link answered 302.", error.Message);
        Assert.Equal(5, loopHandler.Requests.Count);
    }

    /// <summary>A server over its limit is asked again when it says to, three times at most.</summary>
    [Theory]
    [InlineData(2, HttpStatusCode.TooManyRequests, true)]
    [InlineData(3, HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(4, HttpStatusCode.TooManyRequests, false)]
    public async Task Photo_WhenTheServerIsBusy_AsksAgain(int busyAnswers, HttpStatusCode status, bool made)
    {
        var asked = 0;
        var (client, handler) = Client(_ => ++asked <= busyAnswers
            ? new HttpResponseMessage(status) { Content = new StringContent("busy"), Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero) } }
            : Json(new { data = new[] { new { b64_json = Convert.ToBase64String(Png) } } }));

        if (made)
            AssertKeptPhoto(await client.PhotoAsync("A flooded street", TestContext.Current.CancellationToken));
        else
            Assert.Equal("The image server answered 429.", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
                client.PhotoAsync("A flooded street", TestContext.Current.CancellationToken))).Message);

        Assert.Equal(made ? busyAnswers + 1 : 4, handler.Requests.Count);
        await _usage.Received(made ? 1 : 0).RecordAsync("flux", Arg.Any<JsonElement>(), 1, Arg.Any<CancellationToken>());
    }

    /// <summary>A wait longer than a minute, or than the time left, is not cut short: the photo is given up on at once.</summary>
    [Theory]
    [InlineData(120, 300)]
    [InlineData(30, 5)]
    public async Task Photo_WhenTheServerAsksForALongWait_GivesUp(int retryAfterSeconds, int timeoutSeconds)
    {
        var (client, handler) = Client(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(retryAfterSeconds)) }
        }, timeoutSeconds: timeoutSeconds);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.PhotoAsync("A flooded street", TestContext.Current.CancellationToken));

        Assert.Equal("The image server answered 429.", error.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Photo_OfALinkThatGivesUpHttps_DoesNotFollowIt()
    {
        var (client, handler) = Client(r => r.Method == HttpMethod.Post ? Json(new { data = new[] { new { url = "https://storage.example.com/1" } } })
            : new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("http://storage.example.com/1.png") } });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.PhotoAsync("A flooded street", TestContext.Current.CancellationToken));

        Assert.Equal("The image server answered a link that cannot be read.", error.Message);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Photo_WhenTheLinkNeverAnswers_BlamesTheLink()
    {
        var (client, _) = Client(r => r.Method == HttpMethod.Post ? Json(new { data = new[] { new { url = "https://storage.example.com/1" } } }) : null, timeoutSeconds: 1);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.PhotoAsync("A flooded street", TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));

        Assert.Equal("The image server made a photo, but its link did not answer in time.", error.Message);
    }

    [Fact]
    public async Task Photo_WhenTheLinksHostIsDown_BlamesTheLink()
    {
        var (client, _) = Client(r => r.Method == HttpMethod.Post ? Json(new { data = new[] { new { url = "https://storage.example.com/1" } } })
            : throw new HttpRequestException(HttpRequestError.NameResolutionError));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.PhotoAsync("A flooded street", TestContext.Current.CancellationToken));

        Assert.Equal("The image server made a photo, but its link could not be read (NameResolutionError).", error.Message);
    }

    [Theory]
    [InlineData("images.local:8080/v1", "The image server's address cannot be used. Check Ai:Image:BaseUrl.")]
    [InlineData("not an address", "The image server's address cannot be used. Check Ai:Image:BaseUrl.")]
    [InlineData("http://127.0.0.1:1/v1", "The image server could not be reached (ConnectionError). Check Ai:Image:BaseUrl.")]
    public async Task Photo_WhenTheServerCannotBeReached_NamesTheSetting(string baseUrl, string message)
    {
        var options = new AiOptions { Enabled = true, Image = new AiImageOptions { Provider = "OpenAI", ModelId = "flux", BaseUrl = baseUrl } };
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(OpenAiImageClient.CreateHandler()));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Router(options, factory).PhotoAsync("A flooded street", TestContext.Current.CancellationToken));

        Assert.Equal(message, error.Message);
    }

    /// <summary>
    /// The client's own timeout is an error, which leaves an article without its photo; a cancel stays a cancel, which stops
    /// the draft.
    /// </summary>
    [Fact]
    public async Task Photo_WhenTheServerIsSlow_IsAnErrorAndNotACancel()
    {
        var (client, _) = Client(_ => null, timeoutSeconds: 1);

        // well under HttpClient's own 100 seconds
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.PhotoAsync("A flooded street", TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));
        Assert.Equal("The image server did not answer in 1 seconds.", error.Message);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.PhotoAsync("A flooded street", new CancellationToken(true)));
    }

    /// <summary>Over real HTTP: a redirect to another host is an error, and that host never hears from Blueprint.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("2025-04-01-preview")]
    public async Task Photo_WhenTheServerRedirects_DoesNotFollow(string apiVersion)
    {
        var ct = TestContext.Current.CancellationToken;
        var reached = 0;
        await using var other = await Serve(c => { Interlocked.Increment(ref reached); return Task.CompletedTask; }, ct);
        await using var server = await Serve(c =>
        {
            c.Response.StatusCode = 307;
            c.Response.Headers.Location = other.Urls.Single() + "/steal";
            return Task.CompletedTask;
        }, ct);
        var services = new ServiceCollection();
        services.AddHttpClient(OpenAiImageClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(OpenAiImageClient.CreateHandler);
        await using var provider = services.BuildServiceProvider();
        var options = new AiOptions
        {
            Enabled = true,
            Image = new AiImageOptions { Provider = "OpenAI", BaseUrl = server.Urls.Single(), ApiKey = "sk-local", ModelId = "flux", ApiVersion = apiVersion }
        };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Router(options, provider.GetRequiredService<IHttpClientFactory>()).PhotoAsync("A flooded street", ct));

        Assert.Equal("The image server answered 307, a redirect, which is not followed. Check Ai:Image:BaseUrl.", error.Message);
        Assert.Equal(0, reached);

        static async Task<WebApplication> Serve(RequestDelegate answer, CancellationToken ct)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            app.Run(answer);
            await app.StartAsync(ct);
            return app;
        }
    }

    /// <summary>A planner who cancels while a photo's link is read stops the draft; it is not a photo that failed.</summary>
    [Fact]
    public async Task Photo_CancelledDuringTheDownload_IsACancel()
    {
        using var planner = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var (client, handler) = Client(r =>
        {
            if (r.Method == HttpMethod.Post)
                return Json(new { data = new[] { new { url = "https://storage.example.com/1" } } });
            planner.Cancel();
            return null;
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.PhotoAsync("A flooded street", planner.Token));

        Assert.Equal(2, handler.Requests.Count);
    }

    /// <summary>
    /// Photos past the limit wait for a turn, whichever request they come from, and the wait does not use up their own time:
    /// four that take 600 ms each finish one after another with 2 seconds each.
    /// </summary>
    [Theory]
    [InlineData(0, 1)]
    [InlineData(2, 2)]
    public async Task Photos_PastTheLimit_WaitTheirTurn(int parallel, int atOnce)
    {
        var ct = TestContext.Current.CancellationToken;
        var (client, handler) = Client(_ => Json(new { data = new[] { new { b64_json = Convert.ToBase64String(Png) } } }),
            i => { i.Parallel = parallel; i.TimeoutSeconds = 2; }, takes: TimeSpan.FromMilliseconds(600));

        var photos = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => client.PhotoAsync("A flooded street", ct)));

        Assert.All(photos, AssertKeptPhoto);
        Assert.Equal((4, atOnce), (handler.Requests.Count, handler.MostAtOnce));
    }

    /// <summary>A photo that fails, or whose planner cancels while it waits, leaves the turn to the next.</summary>
    [Fact]
    public async Task Photos_ThatFailOrAreCancelled_GiveUpTheirTurn()
    {
        var ct = TestContext.Current.CancellationToken;
        var asked = 0;
        var (client, _) = Client(_ => ++asked == 1 ? new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("") }
            : Json(new { data = new[] { new { b64_json = Convert.ToBase64String(Png) } } }), takes: TimeSpan.FromMilliseconds(200));
        using var planner = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var failing = client.PhotoAsync("A flooded street", ct);
        var cancelled = client.PhotoAsync("A flooded street", planner.Token);
        planner.Cancel();

        await Assert.ThrowsAsync<InvalidOperationException>(() => failing);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        AssertKeptPhoto(await client.PhotoAsync("A flooded street", ct).WaitAsync(TimeSpan.FromSeconds(20), ct));
    }

    [Theory]
    [InlineData(null, 0, 0, 0, 600)]
    [InlineData("OpenAI", 0, 0, 1, 600)]
    [InlineData("OpenAI", 6, 90, 6, 90)]
    [InlineData("Bedrock", 3, 90, 3, 90)]
    public void ImageModel_LimitsAnOpenAiServerToOnePhotoAtOnce(string provider, int parallel, int timeoutSeconds, int parallelUsed, int timeoutUsed)
    {
        var image = new AiOptions { TimeoutSeconds = 600, Image = new AiImageOptions { Provider = provider, Parallel = parallel, TimeoutSeconds = timeoutSeconds } }.ImageModel();

        Assert.Equal((parallelUsed, timeoutUsed), (image.Parallel, image.TimeoutSeconds));
    }

    /// <summary>The settings from before Ai:Image still choose Bedrock, and never name another provider's model.</summary>
    [Fact]
    public void ImageModel_FallsBackToTheOlderBedrockSettings()
    {
        var older = new AiOptions { ImageModelId = "stability.core", ImageRegion = "us-west-2" };
        Assert.Equal((AiOptions.Bedrock, "stability.core", "us-west-2", true), Chosen(older));

        older.Image = new AiImageOptions { Provider = "bedrock", ModelId = "stability.ultra", Region = "eu-west-1" };
        Assert.Equal((AiOptions.Bedrock, "stability.ultra", "eu-west-1", true), Chosen(older));

        older.Image = new AiImageOptions { Provider = "openai", BaseUrl = "http://images.local/v1" };
        Assert.Equal((AiOptions.OpenAi, null, "us-west-2", false), Chosen(older));

        static (string, string, string, bool) Chosen(AiOptions options)
        {
            var image = options.ImageModel();
            return (image.Provider, image.ModelId, image.Region, image.IsComplete);
        }
    }

    [Theory]
    [InlineData(true, null, null, null, false)]
    [InlineData(true, null, "stability.core", null, true)]
    [InlineData(false, null, "stability.core", null, false)]
    [InlineData(true, "OpenAI", "flux", null, false)]
    [InlineData(true, "OpenAI", null, "http://images.local/v1", false)]
    [InlineData(true, " openai ", "flux", "http://images.local/v1", true)]
    [InlineData(false, "OpenAI", "flux", "http://images.local/v1", false)]
    [InlineData(true, "Vertex", "imagen", "http://images.local/v1", false)]
    public void IsConfigured_NeedsAIOnAndWhatTheProviderNeeds(bool enabled, string provider, string modelId, string baseUrl, bool configured)
    {
        var options = new AiOptions { Enabled = enabled, Image = new AiImageOptions { Provider = provider, ModelId = modelId, BaseUrl = baseUrl } };

        Assert.Equal(configured, Router(options, Substitute.For<IHttpClientFactory>()).IsConfigured);
    }

    /// <summary>
    /// A real photo from each live provider the environment names, so builds never call out: BLUEPRINT_LIVE_IMAGE_BASE_URL with
    /// _MODEL, and optionally _API_KEY, _API_VERSION (Azure) and _SIZE; and BLUEPRINT_LIVE_BEDROCK_IMAGE_MODEL with _REGION.
    /// BLUEPRINT_LIVE_IMAGE_OUT names a folder to keep them in.
    /// </summary>
    [Theory]
    [InlineData(AiOptions.OpenAi)]
    [InlineData(AiOptions.Bedrock)]
    public async Task Live_MakesAPhoto(string provider)
    {
        static string Env(string name) => Environment.GetEnvironmentVariable("BLUEPRINT_LIVE_" + name);
        var openAi = provider == AiOptions.OpenAi;
        Assert.SkipWhen(string.IsNullOrWhiteSpace(Env(openAi ? "IMAGE_BASE_URL" : "BEDROCK_IMAGE_MODEL")), $"No live {provider} image model is configured.");
        var options = new AiOptions
        {
            Enabled = true,
            TimeoutSeconds = 300,
            Image = openAi
                ? new AiImageOptions { Provider = provider, BaseUrl = Env("IMAGE_BASE_URL"), ModelId = Env("IMAGE_MODEL"), ApiKey = Env("IMAGE_API_KEY"), ApiVersion = Env("IMAGE_API_VERSION"), Size = Env("IMAGE_SIZE") }
                : new AiImageOptions { ModelId = Env("BEDROCK_IMAGE_MODEL"), Region = Env("BEDROCK_IMAGE_REGION") }
        };
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(OpenAiImageClient.CreateHandler()));

        var photo = await Router(options, factory).PhotoAsync("Utility crews restore power at a substation after a storm.", TestContext.Current.CancellationToken);

        using var kept = TestPhoto.Read(photo, out var format);
        Assert.Equal(SKEncodedImageFormat.Jpeg, format);
        Assert.InRange(kept.Width, 512, AiPhoto.MaxWidth);
        if (Env("IMAGE_OUT") is string folder && folder.Length > 0)
            await System.IO.File.WriteAllBytesAsync(System.IO.Path.Combine(folder, provider + ".jpg"), Convert.FromBase64String(photo[(photo.IndexOf(',') + 1)..]), TestContext.Current.CancellationToken);
    }

    private static void AssertKeptPhoto(string photo)
    {
        using var kept = TestPhoto.Read(photo, out var format);
        Assert.Equal((SKEncodedImageFormat.Jpeg, 1280, 720), (format, kept.Width, kept.Height));
    }

    private static HttpResponseMessage Json(object answer) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(answer), Encoding.UTF8, "application/json") };

    private AiImageRouter Router(AiOptions options, IHttpClientFactory factory) =>
        new(options, new BedrockAiImageClient(options, _usage), new OpenAiImageClient(factory, options, _usage), _turns);

    private (IAiImageClient, Handler) Client(Func<HttpRequestMessage, HttpResponseMessage> answer, Action<AiImageOptions> change = null, int timeoutSeconds = 30, TimeSpan takes = default)
    {
        var handler = new Handler(answer, takes);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(handler, disposeHandler: false));
        var image = new AiImageOptions { Provider = "OpenAI", BaseUrl = "http://images.local/v1/", ApiKey = "sk-local", ModelId = "flux" };
        change?.Invoke(image);
        return (Router(new AiOptions { Enabled = true, TimeoutSeconds = timeoutSeconds, Image = image }, factory), handler);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer, TimeSpan takes) : HttpMessageHandler
    {
        private int _now;
        private int _most;

        /// <summary>The most requests that were waiting for an answer at once</summary>
        public int MostAtOnce => _most;

        public List<(string Uri, string Authorization, string ApiKey, string Body)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct);
            lock (Requests)
                Requests.Add((request.RequestUri.AbsoluteUri, request.Headers.Authorization?.ToString(),
                    request.Headers.TryGetValues("api-key", out var keys) ? keys.Single() : null, body));
            var now = Interlocked.Increment(ref _now);
            lock (Requests)
                _most = Math.Max(_most, now);
            try
            {
                await Task.Delay(takes, ct);
            }
            finally
            {
                Interlocked.Decrement(ref _now);
            }
            var response = answer(request);
            // no answer is a server that never gives one
            if (response == null)
                await Task.Delay(Timeout.Infinite, ct);
            return response;
        }
    }
}
