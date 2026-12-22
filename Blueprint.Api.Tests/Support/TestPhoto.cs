// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using SkiaSharp;

namespace Blueprint.Api.Tests.Support;

/// <summary>Pictures for the image client tests</summary>
public static class TestPhoto
{
    public static byte[] Bytes(int width, int height, SKEncodedImageFormat format)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.SteelBlue);
        using var data = bitmap.Encode(format, 90);
        return data.ToArray();
    }

    public static string DataUri(int width, int height, SKEncodedImageFormat format) =>
        $"data:image/{format.ToString().ToLowerInvariant()};base64,{Convert.ToBase64String(Bytes(width, height, format))}";

    public static SKBitmap Read(string dataUri, out SKEncodedImageFormat format)
    {
        var bytes = Convert.FromBase64String(dataUri[(dataUri.IndexOf(',') + 1)..]);
        using var codec = SKCodec.Create(new SKMemoryStream(bytes));
        format = codec.EncodedFormat;
        return SKBitmap.Decode(bytes);
    }
}
