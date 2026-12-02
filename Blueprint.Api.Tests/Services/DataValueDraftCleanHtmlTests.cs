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
}
