// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Ganss.Xss;

namespace Blueprint.Api.Services
{
    /// <summary>
    /// Makes article HTML survive Gallery's and Blueprint's sanitizers, which strip style attributes, style blocks,
    /// inline SVG, scripts and event handlers. What styling the HTML carries must be presentational attributes on
    /// tables and font tags, and each graphic an image. Inline SVG becomes an SVG data URI image with a size and alt
    /// text; the browser turns those into PNG before saving, for the views that show only PNG.
    /// </summary>
    public static class GalleryArticleHtml
    {
        public const int ArticleWidth = 720;
        public const int ProfileWidth = 680;
        public const string PaperColor = "#FFFFFF";
        public const string InkColor = "#1A1A1A";
        private const int DefaultSvgWidth = 120;
        private const int DefaultSvgHeight = 40;
        private static readonly HtmlParser Parser = new();
        private static readonly Regex ViewBox = new(@"^\s*[-\d.]+[\s,]+[-\d.]+[\s,]+([\d.]+)[\s,]+([\d.]+)\s*$");

        /// <summary>
        /// Returns the HTML with everything the sanitizers would strip removed, and inline SVG turned into images.
        /// Each correction is added to notes. With a paper width, the HTML is also placed on white paper with dark
        /// text, so it reads the same in light and dark themes as a real document would.
        /// </summary>
        public static string Prepare(string html, List<string> notes = null, int? paperWidth = null)
        {
            if (string.IsNullOrWhiteSpace(html))
                return html;
            notes ??= new List<string>();
            var document = Parser.ParseDocument($"<body>{html}</body>");
            var body = document.Body;

            var removed = body.QuerySelectorAll("script, style, link, meta, iframe, object, embed, noscript, template").ToList();
            foreach (var element in removed)
                element.Remove();
            if (removed.Count > 0)
                notes.Add($"Removed {removed.Count} script, style or embedded {(removed.Count == 1 ? "element" : "elements")}.");

            var styles = 0;
            var handlers = 0;
            foreach (var element in body.QuerySelectorAll("*").Where(e => !IsInSvg(e)).ToList())
            {
                foreach (var attribute in element.Attributes.ToList())
                {
                    if (attribute.Name.Equals("style", StringComparison.OrdinalIgnoreCase))
                    {
                        element.RemoveAttribute(attribute.Name);
                        styles++;
                    }
                    else if (attribute.Name.StartsWith("on", StringComparison.OrdinalIgnoreCase))
                    {
                        element.RemoveAttribute(attribute.Name);
                        handlers++;
                    }
                }
            }
            if (styles > 0)
                notes.Add($"Removed {styles} style {(styles == 1 ? "attribute" : "attributes")}, which Gallery does not show.");
            if (handlers > 0)
                notes.Add($"Removed {handlers} event {(handlers == 1 ? "handler" : "handlers")}.");

            var svgs = body.QuerySelectorAll("svg").Where(s => s.ParentElement == null || !IsInSvg(s.ParentElement)).ToList();
            foreach (var svg in svgs)
                svg.Replace(ToImage(document, svg));

            foreach (var image in body.QuerySelectorAll("img"))
            {
                if (string.IsNullOrWhiteSpace(image.GetAttribute("alt")))
                    image.SetAttribute("alt", "Exercise image");
                var src = image.GetAttribute("src") ?? "";
                if (!src.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) && !src.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    notes.Add($"Removed an image from {Shorten(src)}; only embedded images and https links are kept.");
                    image.Remove();
                }
            }

            var prepared = Sanitize(body.InnerHtml, notes).Trim();
            return paperWidth.HasValue ? OnPaper(prepared, paperWidth.Value) : prepared;
        }

        /// <summary>
        /// Places the HTML on a white table with dark default text, unless it already is. Text and cells that set no
        /// colour of their own otherwise take the page's, which in a dark theme is light text on a dark background.
        /// </summary>
        public static string OnPaper(string html, int width)
        {
            if (string.IsNullOrWhiteSpace(html) || IsOnPaper(html))
                return html;
            return $"<table width=\"{width}\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\" bgcolor=\"{PaperColor}\"><tbody><tr><td>" +
                $"<font color=\"{InkColor}\">{html}</font></td></tr></tbody></table>";
        }

        private static bool IsOnPaper(string html) => Ink(Parser.ParseDocument($"<body>{html}</body>").Body) != null;

        /// <summary>
        /// The ink, when the body is on paper: one white table, holding one cell, holding only the ink. Null when it isn't,
        /// so something added to a document on paper can go inside it rather than after it.
        /// </summary>
        public static IElement Ink(IElement body)
        {
            if (body.ChildElementCount != 1 || body.FirstElementChild is not { LocalName: "table" } table
                || !string.Equals(table.GetAttribute("bgcolor"), PaperColor, StringComparison.OrdinalIgnoreCase))
                return null;
            var cells = table.QuerySelectorAll("td").Where(td => td.Closest("table") == table).ToList();
            return cells.Count == 1 && cells[0].ChildElementCount == 1 && cells[0].FirstElementChild is { LocalName: "font" } ink
                && string.Equals(ink.GetAttribute("color"), InkColor, StringComparison.OrdinalIgnoreCase) ? ink : null;
        }

        /// <summary>The elements the sanitizer removes together with everything inside them</summary>
        public static IReadOnlyCollection<string> DroppedWithContent => _droppedWithContent;

        /// <summary>The problems that would keep the HTML from showing in Gallery as written, empty when there are none</summary>
        public static List<string> Problems(string html)
        {
            var problems = new List<string>();
            if (string.IsNullOrWhiteSpace(html))
                return problems;
            var body = Parser.ParseDocument($"<body>{html}</body>").Body;
            if (body.QuerySelector("script, style") != null)
                problems.Add("a script or style element");
            if (body.QuerySelector("svg") != null)
                problems.Add("inline SVG");
            if (body.QuerySelectorAll("*").Any(e => e.Attributes.Any(a => a.Name == "style" || a.Name.StartsWith("on"))))
                problems.Add("a style attribute or event handler");
            if (body.QuerySelectorAll("img").Any(i => string.IsNullOrWhiteSpace(i.GetAttribute("alt"))))
                problems.Add("an image without alt text");
            return problems;
        }

        private static bool IsInSvg(IElement element)
        {
            for (var e = element; e != null; e = e.ParentElement)
            {
                if (e.LocalName == "svg")
                    return true;
            }
            return false;
        }

        // an SVG image needs its namespace and a size, or Firefox will not draw it
        private static IElement ToImage(IDocument document, IElement svg)
        {
            var (width, height) = Size(svg);
            svg.SetAttribute("xmlns", "http://www.w3.org/2000/svg");
            svg.SetAttribute("width", width.ToString(CultureInfo.InvariantCulture));
            svg.SetAttribute("height", height.ToString(CultureInfo.InvariantCulture));
            var alt = svg.GetAttribute("aria-label")
                ?? svg.QuerySelector("title")?.TextContent
                ?? "Exercise graphic";
            foreach (var attribute in svg.QuerySelectorAll("*").SelectMany(e => e.Attributes.Where(a => a.Name.StartsWith("on")).Select(a => (e, a.Name))).ToList())
                attribute.e.RemoveAttribute(attribute.Name);
            foreach (var script in svg.QuerySelectorAll("script, foreignObject").ToList())
                script.Remove();

            // the parser has already turned named entities into characters, so the markup is plain XML but for the one entity
            // the HTML serializer writes back, a no-break space, which SVG does not define and a browser will not draw past
            var markup = svg.OuterHtml.Replace("&nbsp;", "&#160;");
            var image = document.CreateElement("img");
            image.SetAttribute("src", "data:image/svg+xml;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(markup)));
            image.SetAttribute("width", width.ToString(CultureInfo.InvariantCulture));
            image.SetAttribute("height", height.ToString(CultureInfo.InvariantCulture));
            image.SetAttribute("alt", alt.Trim());
            return image;
        }

        private static (int Width, int Height) Size(IElement svg)
        {
            int? Pixels(string value) =>
                value != null && double.TryParse(value.Replace("px", "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && number > 0 && number < 100_000
                    ? (int)Math.Round(number) : null;
            var width = Pixels(svg.GetAttribute("width"));
            var height = Pixels(svg.GetAttribute("height"));
            var viewBox = ViewBox.Match(svg.GetAttribute("viewBox") ?? svg.GetAttribute("viewbox") ?? "");
            // the model writes the viewBox, so a value such as "." or "1.2.3", or one too large for a pixel size, falls back
            if (viewBox.Success
                && double.TryParse(viewBox.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var vw)
                && double.TryParse(viewBox.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var vh))
            {
                if (vw > 0 && vh > 0 && vw < 100_000 && vh < 100_000)
                {
                    // a size worked out from an odd ratio can still be too large for a pixel size; it is then left to the default
                    width ??= Size(height.HasValue ? height.Value * vw / vh : vw);
                    height ??= width.HasValue ? Size(width.Value * vh / vw) : null;
                }
            }
            return (width ?? DefaultSvgWidth, height ?? DefaultSvgHeight);

            static int? Size(double value) => value >= 1 && value < 100_000 ? (int)Math.Round(value) : null;
        }

        /// <summary>The media type of a data: URI, "image/png" when it names none (data:,... or data:image/png,...)</summary>
        public static string DataUriType(string dataUri)
        {
            var end = dataUri.IndexOfAny([';', ',']);
            var type = end > 5 ? dataUri[5..end] : "";
            return string.IsNullOrWhiteSpace(type) ? "image/png" : type;
        }

        // what an article may hold once the corrections above are made; everything else is removed, so a construct the
        // steps above do not know (a noscript, a javascript: link, a form) cannot carry active content into Gallery
        private static readonly string[] _droppedWithContent =
        [
            "script", "style", "noscript", "template", "textarea", "title", "iframe", "frame", "frameset", "object", "embed",
            "applet", "svg", "math", "xmp", "noembed", "noframes", "form", "button", "select", "input", "option", "base", "link", "meta"
        ];
        private static readonly Regex _imageDataUri = new(@"^data:image/(png|jpe?g|gif|webp|svg\+xml)[;,]", RegexOptions.IgnoreCase);

        private static string Sanitize(string html, List<string> notes)
        {
            var sanitizer = new HtmlSanitizer { KeepChildNodes = true };
            foreach (var tag in _droppedWithContent)
                sanitizer.AllowedTags.Remove(tag);
            sanitizer.AllowedTags.Add("font");
            sanitizer.AllowedAttributes.Add("face");
            sanitizer.AllowedAttributes.Remove("style");
            sanitizer.AllowedAttributes.Remove("action");
            sanitizer.AllowedAttributes.Remove("formaction");
            sanitizer.AllowedSchemes.Clear();
            sanitizer.AllowedSchemes.Add("https");
            sanitizer.AllowedSchemes.Add("http");
            sanitizer.AllowedSchemes.Add("mailto");
            sanitizer.AllowedSchemes.Add("data");
            var removed = 0;
            sanitizer.RemovingTag += (_, e) =>
            {
                if (Array.IndexOf(_droppedWithContent, e.Tag.LocalName) >= 0)
                    e.Tag.TextContent = "";
                removed++;
            };
            sanitizer.RemovingAttribute += (_, _) => removed++;
            // a data: URI is an embedded picture on an image and nothing anywhere else
            sanitizer.FilterUrl += (_, e) =>
            {
                if (e.OriginalUrl.TrimStart().StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                    && !(e.Tag.LocalName == "img" && _imageDataUri.IsMatch(e.OriginalUrl.TrimStart())))
                    e.SanitizedUrl = null;
                // an image is embedded or an https link, as the step above keeps them
                else if (e.Tag.LocalName == "img" && !e.OriginalUrl.TrimStart().StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                    && !e.OriginalUrl.TrimStart().StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    e.SanitizedUrl = null;
            };
            var sanitized = sanitizer.Sanitize(html);
            if (removed > 0)
                notes.Add($"Removed {removed} {(removed == 1 ? "element or attribute" : "elements or attributes")} that Gallery does not allow.");
            return sanitized;
        }

        private static string Shorten(string value) => value.Length <= 60 ? value : value[..60] + "...";
    }
}
