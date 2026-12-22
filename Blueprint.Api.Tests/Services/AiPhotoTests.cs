// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using Blueprint.Api.Services;
using Blueprint.Api.Tests.Support;
using SkiaSharp;
using Xunit;

namespace Blueprint.Api.Tests.Services;

/// <summary><c>AiPhoto</c> - a model's picture made the size, shape and format an article keeps.</summary>
public class AiPhotoTests
{
    [Theory]
    [InlineData(1536, 1024, 1280, 720)]
    [InlineData(2688, 1536, 1280, 720)]
    [InlineData(1024, 1536, 1024, 576)]
    [InlineData(1792, 512, 910, 512)]
    [InlineData(640, 360, 640, 360)]
    public void Prepare_CropsTo16By9AndNeverEnlarges(int width, int height, int keptWidth, int keptHeight)
    {
        var photo = AiPhoto.Prepare(TestPhoto.DataUri(width, height, SKEncodedImageFormat.Png));

        Assert.StartsWith("data:image/jpeg;base64,", photo);
        using var kept = TestPhoto.Read(photo, out var format);
        Assert.Equal((SKEncodedImageFormat.Jpeg, keptWidth, keptHeight), (format, kept.Width, kept.Height));
    }

    /// <summary>The top and bottom bands of a square photo are cropped away, and its middle kept.</summary>
    [Fact]
    public void Prepare_KeepsTheMiddle()
    {
        using var square = new SKBitmap(900, 900);
        square.Erase(SKColors.Red);
        using (var canvas = new SKCanvas(square))
        using (var blue = new SKPaint { Color = SKColors.Blue })
            canvas.DrawRect(0, 190, 900, 520, blue);
        using var png = square.Encode(SKEncodedImageFormat.Png, 100);

        using var kept = TestPhoto.Read(AiPhoto.Prepare("data:image/png;base64," + Convert.ToBase64String(png.ToArray())), out _);

        foreach (var y in new[] { 3, kept.Height / 2, kept.Height - 4 })
        {
            var pixel = kept.GetPixel(kept.Width / 2, y);
            Assert.True(pixel.Blue > 200 && pixel.Red < 60, $"row {y} is {pixel}");
        }
    }

    [Theory]
    [InlineData(SKEncodedImageFormat.Png)]
    [InlineData(SKEncodedImageFormat.Jpeg)]
    [InlineData(SKEncodedImageFormat.Webp)]
    public void Prepare_OfAPictureCutShort_SaysSo(SKEncodedImageFormat format)
    {
        // noise, so the picture's data runs the length of the file
        using var noise = new SKBitmap(320, 180);
        var random = new Random(1);
        for (var y = 0; y < noise.Height; y++)
            for (var x = 0; x < noise.Width; x++)
                noise.SetPixel(x, y, new SKColor((uint)random.Next() | 0xFF000000));
        using var data = noise.Encode(format, 90);
        var whole = data.ToArray();
        Assert.StartsWith("data:image/jpeg", AiPhoto.Prepare("data:image/png;base64," + Convert.ToBase64String(whole)));

        var error = Assert.Throws<InvalidOperationException>(() => AiPhoto.Prepare("data:image/png;base64," + Convert.ToBase64String(whole[..(whole.Length / 2)])));

        Assert.Equal("The image model's answer is not a picture that can be read.", error.Message);
    }

    /// <summary>A small file can declare a picture that takes gigabytes to decode.</summary>
    [Fact]
    public void Prepare_OfAHugePicture_RefusesIt()
    {
        var error = Assert.Throws<InvalidOperationException>(() => AiPhoto.Prepare(TestPhoto.DataUri(8000, 5001, SKEncodedImageFormat.Png)));

        Assert.Equal("The image model's picture is too large (8000 by 5001).", error.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("nothing")]
    [InlineData("data:image/png;base64,not base64")]
    [InlineData("data:image/png;base64,QUJD")]
    public void Prepare_OfWhatIsNotAPicture_SaysSo(string dataUri)
    {
        var error = Assert.Throws<InvalidOperationException>(() => AiPhoto.Prepare(dataUri));

        Assert.Equal("The image model's answer is not a picture that can be read.", error.Message);
    }
}
