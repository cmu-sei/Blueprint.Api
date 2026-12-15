// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

using Blueprint.Api.Services;
using Xunit;

namespace Blueprint.Api.Tests.Services;

public class DataValueDraftCleanHtmlTests
{
    /// <summary>An inject document's table of indicators keeps its rows and cells, and the table its border and spacing; other attributes are dropped.</summary>
    [Fact]
    public void CleanHtml_KeepsATablesStructure()
    {
        var html = "<table border=\"1\" cellpadding=\"6\" style=\"x\"><thead><tr><th>Indicator</th></tr></thead><tbody><tr><td onclick=\"x()\">203.0.113.10</td></tr></tbody></table>";

        Assert.Equal(
            "<table border=\"1\" cellpadding=\"6\"><thead><tr><th>Indicator</th></tr></thead><tbody><tr><td>203.0.113.10</td></tr></tbody></table>",
            DataValueDraftService.CleanHtml(html));
    }

    /// <summary>Tags outside the list, and scripts with their content, are still removed.</summary>
    [Fact]
    public void CleanHtml_StillDropsScriptsAndOtherTags()
    {
        Assert.Equal("<p>Hi</p>", DataValueDraftService.CleanHtml("<div><p>Hi</p><script>alert(1)</script></div>"));
    }

    /// <summary>
    /// Nesting or breaking a tag cannot rebuild markup the list removes: the result never holds an element outside the
    /// list or an attribute but a table's spacing.
    /// </summary>
    [Theory]
    [InlineData("<<x>img src=x onerror=alert(1)>")]
    [InlineData("<p>text</p><img src=x onerror=alert(1)")]
    [InlineData("<scr<script>ipt>alert(1)</script>")]
    [InlineData("<noscript><p title=\"</noscript><img src=x onerror=alert(1)>\"></noscript>")]
    [InlineData("<a href=\"javascript:alert(1)\">click</a>")]
    [InlineData("<svg><script>alert(1)</script></svg>")]
    [InlineData("<math><mtext><table><mglyph><style><img src=x onerror=alert(1)>")]
    [InlineData("<p onmouseover=\"alert(1)\">x</p>")]
    [InlineData("<table border=\"1 onmouseover=alert(1)\"><tr><td>x</td></tr></table>")]
    public void CleanHtml_LeavesNoActiveMarkup(string html)
    {
        var cleaned = DataValueDraftService.CleanHtml(html);
        var body = new AngleSharp.Html.Parser.HtmlParser().ParseDocument($"<body>{cleaned}</body>").Body;

        Assert.All(body.QuerySelectorAll("*"), e =>
        {
            Assert.Contains(e.LocalName, new[] { "p", "br", "ul", "ol", "li", "strong", "b", "em", "i", "u", "h3", "h4", "blockquote", "table", "thead", "tbody", "tr", "th", "td" });
            Assert.All(e.Attributes, a => Assert.True(e.LocalName == "table" && a.Name is "border" or "cellpadding" or "cellspacing", $"{e.LocalName} kept {a.Name}"));
        });
    }

    /// <summary>A tag outside the list is unwrapped, so its text stays.</summary>
    [Fact]
    public void CleanHtml_KeepsTheTextOfAnUnknownTag()
    {
        Assert.Equal("<p>Call <strong>now</strong></p>", DataValueDraftService.CleanHtml("<p><span class=\"x\">Call</span> <strong>now</strong></p>"));
    }
}
