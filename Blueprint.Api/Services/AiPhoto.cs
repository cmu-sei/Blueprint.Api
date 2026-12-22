// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

using System;
using SkiaSharp;

namespace Blueprint.Api.Services
{
    /// <summary>
    /// Makes an image model's photo the one Blueprint keeps. Models answer in PNG, WebP or JPEG, in shapes of their own and
    /// at sizes several times what an article shows, and each photo is stored inside its article's HTML.
    /// </summary>
    public static class AiPhoto
    {
        public const int MaxWidth = 1280;
        public const int Quality = 80;
        // well past what image models make; the memory a picture takes is by its pixels, whatever its file's size
        private const long MaxPixels = 40_000_000;

        /// <summary>The photo, cropped about its middle to 16:9 and at most 1280 pixels wide, as a JPEG data URI</summary>
        public static string Prepare(string dataUri)
        {
            var comma = dataUri?.IndexOf(',') ?? -1;
            if (comma < 0)
                throw Unreadable();
            byte[] data;
            try
            {
                data = Convert.FromBase64String(dataUri[(comma + 1)..]);
            }
            catch (FormatException)
            {
                throw Unreadable();
            }
            return "data:image/jpeg;base64," + Convert.ToBase64String(Prepare(data));
        }

        private static byte[] Prepare(byte[] data)
        {
            using var encoded = SKData.CreateCopy(data);
            using var codec = SKCodec.Create(encoded) ?? throw Unreadable();
            if ((long)codec.Info.Width * codec.Info.Height > MaxPixels)
                throw new InvalidOperationException($"The image model's picture is too large ({codec.Info.Width} by {codec.Info.Height}).");
            // decoded here and not while drawing, where a picture cut short would leave blank rows and no error
            using var bitmap = new SKBitmap(new SKImageInfo(codec.Info.Width, codec.Info.Height));
            if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success)
                throw Unreadable();
            // shares the pixels, where an image of a bitmap that can change copies them
            bitmap.SetImmutable();
            using var photo = SKImage.FromBitmap(bitmap);
            // the largest 16:9 part of the photo
            var width = Math.Min(photo.Width, photo.Height * 16f / 9);
            var height = width * 9 / 16;
            var source = SKRect.Create((photo.Width - width) / 2, (photo.Height - height) / 2, width, height);
            var keptWidth = Math.Max(1, Math.Min(MaxWidth, (int)Math.Round(width)));
            var info = new SKImageInfo(keptWidth, Math.Max(1, (int)Math.Round(keptWidth * 9 / 16f)));

            using var surface = SKSurface.Create(info) ?? throw Unreadable();
            surface.Canvas.Clear(SKColors.White);
            surface.Canvas.DrawImage(photo, source, SKRect.Create(info.Width, info.Height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            using var kept = surface.Snapshot();
            using var jpeg = kept.Encode(SKEncodedImageFormat.Jpeg, Quality);
            return jpeg.ToArray();
        }

        private static InvalidOperationException Unreadable() => new("The image model's answer is not a picture that can be read.");
    }
}
