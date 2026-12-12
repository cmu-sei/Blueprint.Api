// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using Blueprint.Api.Automation;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Blueprint.Api.Tests.Automation;

public class AutomationErrorsTests
{
    private static readonly IReadOnlyDictionary<string, IEnumerable<string>> NoHeaders = new Dictionary<string, IEnumerable<string>>();

    private static Player.Vm.Api.ApiException<Player.Vm.Api.ProblemDetails> VmProblem(
        int status, string title, string detail = null) =>
        new("Problem response", status, null, NoHeaders,
            new Player.Vm.Api.ProblemDetails { Status = status, Title = title, Detail = detail }, null);

    /// <summary>
    /// The client's message says only "Problem response", the status and an empty response; the result gets what the
    /// API said instead. vm.api puts a refusal's reason in the title, a server error's in the detail.
    /// </summary>
    [Theory]
    [InlineData(400, "The VM is locked by another operation", null, "The VM is locked by another operation (status 400)")]
    [InlineData(500, "A server error occurred.", "Proxmox refused the snapshot", "A server error occurred. Proxmox refused the snapshot (status 500)")]
    [InlineData(400, "Bad Request", "The snapshot name is in use", "Bad Request: The snapshot name is in use (status 400)")]
    [InlineData(400, null, "No guest agent is running", "No guest agent is running (status 400)")]
    [InlineData(400, "Not found", "Not found", "Not found (status 400)")]
    public void APlayerVmProblem_IsDescribedByWhatTheApiSaid(int status, string title, string detail, string expected)
    {
        var ex = VmProblem(status, title, detail);
        Assert.DoesNotContain(detail ?? title, ex.Message);

        Assert.Equal(expected, AutomationErrors.Describe(ex));
    }

    [Fact]
    public void AProblemThatSaysNothing_KeepsTheClientsMessage()
    {
        var ex = VmProblem(400, null, " ");

        Assert.Equal(ex.Message, AutomationErrors.Describe(ex));
    }

    /// <summary>ASP.NET's validation problem names each field's errors, which the clients keep as a JSON extension.</summary>
    [Fact]
    public void AValidationProblem_ListsItsErrors()
    {
        var problem = new Player.Vm.Api.ProblemDetails { Status = 400, Title = "One or more validation errors occurred." };
        problem.AdditionalProperties["errors"] = JObject.Parse("""{"Name": ["The Name field is required."], "Size": ["Too big.", "Not a number."]}""");
        var ex = new Player.Vm.Api.ApiException<Player.Vm.Api.ProblemDetails>("Problem response", 400, null, NoHeaders, problem, null);

        Assert.Equal(
            "One or more validation errors occurred. Name: The Name field is required. Size: Too big. Not a number. (status 400)",
            AutomationErrors.Describe(ex));
    }

    /// <summary>Player, CITE and Gallery each have their own generated client and exception, all read the same way.</summary>
    [Fact]
    public void EveryCrucibleClientsProblem_IsDescribed()
    {
        Exception[] problems =
        [
            new Player.Api.Client.ApiException<Player.Api.Client.ProblemDetails>("Problem response", 403, null, NoHeaders,
                new Player.Api.Client.ProblemDetails { Title = "You may not notify this view" }, null),
            new Cite.Api.Client.ApiException<Cite.Api.Client.ProblemDetails>("Problem response", 403, null, NoHeaders,
                new Cite.Api.Client.ProblemDetails { Title = "You may not notify this view" }, null),
            new Gallery.Api.Client.ApiException<Gallery.Api.Client.ProblemDetails>("Problem response", 403, null, NoHeaders,
                new Gallery.Api.Client.ProblemDetails { Title = "You may not notify this view" }, null),
        ];

        Assert.All(problems, ex => Assert.Equal("You may not notify this view (status 403)", AutomationErrors.Describe(ex)));
    }

    [Fact]
    public void AnyOtherException_IsDescribedByItsMessage()
    {
        Assert.Equal("connection refused", AutomationErrors.Describe(new InvalidOperationException("connection refused")));
        var plain = new Player.Vm.Api.ApiException("Unexpected response", 502, "bad gateway", NoHeaders, null);
        Assert.Equal(plain.Message, AutomationErrors.Describe(plain));
    }
}
