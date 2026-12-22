// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Amazon;
using Amazon.BedrockRuntime;
using Amazon.BedrockRuntime.Model;
using Blueprint.Api.Infrastructure.Options;

namespace Blueprint.Api.Services
{
    public interface IAiImageClient
    {
        /// <summary>Whether an image model is set, so articles may ask for photos</summary>
        bool IsConfigured { get; }

        /// <summary>A realistic news photo of the scene, as a JPEG data URI</summary>
        Task<string> PhotoAsync(string scene, CancellationToken ct);
    }

    /// <summary>Asks the provider Ai:Image names for each photo, and makes it the size and format Blueprint keeps</summary>
    public class AiImageRouter : IAiImageClient
    {
        private readonly AiOptions _options;
        private readonly BedrockAiImageClient _bedrock;
        private readonly OpenAiImageClient _openAi;
        private readonly AiImageTurns _turns;

        public AiImageRouter(AiOptions options, BedrockAiImageClient bedrock, OpenAiImageClient openAi, AiImageTurns turns)
        {
            _turns = turns;
            _options = options;
            _bedrock = bedrock;
            _openAi = openAi;
        }

        public bool IsConfigured => _options.Enabled && _options.ImageModel().IsComplete;

        public async Task<string> PhotoAsync(string scene, CancellationToken ct)
        {
            if (!IsConfigured)
                throw new InvalidOperationException("No image model is configured on this server.");
            var model = _options.ImageModel();
            IAiImageClient client = model.Provider == AiOptions.OpenAi ? _openAi : _bedrock;
            string photo;
            // the client's time limit starts once the photo has its turn, so waiting for one does not use it up
            using (await _turns.WaitAsync(model.Parallel, ct))
                photo = await client.PhotoAsync(scene, ct);
            return AiPhoto.Prepare(photo);
        }
    }

    /// <summary>
    /// Holds the photos asked for at once to Ai:Image:Parallel, across every request to this instance of the API. A server that
    /// makes one at a time would otherwise queue them itself, with each one's time limit running.
    /// </summary>
    public class AiImageTurns
    {
        private readonly object _lock = new();
        private SemaphoreSlim _turns;
        private int _limit;

        /// <summary>Waits for a turn, which ends when the result is disposed; a limit of 0 is no limit</summary>
        public async Task<IDisposable> WaitAsync(int limit, CancellationToken ct)
        {
            if (limit <= 0)
                return null;
            SemaphoreSlim turns;
            lock (_lock)
            {
                // settings can change while the API runs; photos already waiting keep the limit they started with
                if (_turns == null || _limit != limit)
                    (_turns, _limit) = (new SemaphoreSlim(limit), limit);
                turns = _turns;
            }
            await turns.WaitAsync(ct);
            return new Turn(turns);
        }

        private sealed class Turn(SemaphoreSlim turns) : IDisposable
        {
            public void Dispose() => turns.Release();
        }
    }

    /// <summary>
    /// News photos from a Stability image model on Bedrock. The models cannot spell, so the photos are asked to hold no
    /// text at all; anything with words in it (logos, maps, charts) stays an SVG the article model draws.
    /// </summary>
    public class BedrockAiImageClient : IAiImageClient
    {
        public const string Style = "Photojournalism news photo, {0}, natural light, realistic, shot on a 35mm lens";
        public const string NegativePrompt =
            "text, letters, words, writing, numbers, signage, caution tape, banners, screens with text, watermark, logo, flag, insignia, " +
            "recognizable face, celebrity, cartoon, illustration";

        private readonly AiOptions _options;
        private readonly IAiUsageRecorder _usage;

        public BedrockAiImageClient(AiOptions options, IAiUsageRecorder usage = null)
        {
            _options = options;
            _usage = usage;
        }

        public bool IsConfigured => _options.Enabled && _options.ImageModel() is { Provider: AiOptions.Bedrock, IsComplete: true };

        public async Task<string> PhotoAsync(string scene, CancellationToken ct)
        {
            if (!IsConfigured)
                throw new InvalidOperationException("No image model is configured on this server.");
            var model = _options.ImageModel();
            var body = new JsonObject
            {
                ["prompt"] = string.Format(Style, scene.Trim().TrimEnd('.')),
                ["negative_prompt"] = NegativePrompt,
                ["aspect_ratio"] = "16:9",
                ["output_format"] = "jpeg"
            };
            var config = new AmazonBedrockRuntimeConfig
            {
                RegionEndpoint = RegionEndpoint.GetBySystemName(model.Region),
                Timeout = TimeSpan.FromSeconds(model.TimeoutSeconds)
            };
            using var client = new AmazonBedrockRuntimeClient(config);
            var response = await client.InvokeModelAsync(new InvokeModelRequest
            {
                ModelId = model.ModelId,
                ContentType = "application/json",
                Accept = "application/json",
                Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(body))
            }, ct);
            if (_usage != null)
                await _usage.RecordAsync(model.ModelId, default, 1, CancellationToken.None);
            return ReadPhoto(JsonDocument.Parse(response.Body).RootElement);
        }

        /// <summary>The first image of a Stability answer as a JPEG data URI; a filtered or empty answer says why</summary>
        public static string ReadPhoto(JsonElement answer)
        {
            var reason = answer.TryGetProperty("finish_reasons", out var reasons) && reasons.ValueKind == JsonValueKind.Array
                ? reasons.EnumerateArray().Select(r => r.ValueKind == JsonValueKind.String ? r.GetString() : null).FirstOrDefault()
                : null;
            if (reason != null)
                throw new InvalidOperationException($"The image model made no photo ({reason}).");
            var image = answer.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array
                ? images.EnumerateArray().Select(i => i.GetString()).FirstOrDefault(i => !string.IsNullOrEmpty(i))
                : null;
            return image == null
                ? throw new InvalidOperationException("The image model made no photo.")
                : "data:image/jpeg;base64," + image;
        }
    }
}
