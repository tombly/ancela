using System.Text.Json;
using FluentAssertions;
using Microsoft.SemanticKernel;

namespace Ancela.Agent.Tests;

/// <summary>
/// On the Responses API a tool's arguments reach the kernel as the JSON values the model wrote,
/// and Semantic Kernel can't convert a JSON string to an enum: from 2026-11-05 every
/// get_recent_emails call that named its folder (an enum until 2026-12-05) failed with "Object of
/// type 'System.Text.Json.JsonElement' cannot be converted to type '…MailFolder'". Chat completions
/// handed tools strings, which convert to any parameter type; the filter does the same.
/// </summary>
public class ToolArgumentFilterTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    public enum Folder { Inbox, Sent, Deleted }

    // get_recent_emails took its folder as this enum until 2026-12-05; a tool with one stands in.
    private static (Kernel Kernel, Func<(Folder? Folder, string? Search)> Got) EnumKernel(bool withFilter)
    {
        (Folder? Folder, string? Search) got = (null, null);
        var kernel = new Kernel();
        kernel.Plugins.AddFromFunctions("Mail", [KernelFunctionFactory.CreateFromMethod(
            (Folder folder = Folder.Inbox, string? search = null) => { got = (folder, search); }, functionName: "list")]);
        if (withFilter)
            kernel.FunctionInvocationFilters.Add(new ToolArgumentFilter());
        return (kernel, () => got);
    }

    [Fact]
    public async Task WithoutTheFilter_AJsonEnumFails_AsInProduction()
    {
        var (kernel, _) = EnumKernel(withFilter: false);

        var call = () => kernel.InvokeAsync("Mail", "list", new KernelArguments { ["folder"] = Json("\"Inbox\"") });

        (await call.Should().ThrowAsync<Exception>()).Which.ToString().Should().Contain("Folder");
    }

    [Theory]
    [InlineData("\"Inbox\"", Folder.Inbox)]
    [InlineData("\"Sent\"", Folder.Sent)]
    [InlineData("\"deleted\"", Folder.Deleted)]
    public async Task AJsonEnum_ReachesTheTool(string folder, Folder expected)
    {
        var (kernel, got) = EnumKernel(withFilter: true);

        await kernel.InvokeAsync("Mail", "list",
            new KernelArguments { ["folder"] = Json(folder), ["search"] = Json("\"invoice march\"") });

        got().Should().Be((expected, "invoice march"));
    }

    [Fact]
    public async Task AJsonNull_LeavesTheParameterAtItsDefault()
    {
        var (kernel, got) = EnumKernel(withFilter: true);

        await kernel.InvokeAsync("Mail", "list", new KernelArguments { ["folder"] = Json("null"), ["search"] = Json("null") });

        got().Should().Be((Folder.Inbox, null));
    }

    [Fact]
    public async Task JsonNumbersAndBooleans_StillConvert()
    {
        int? count = null;
        bool? flag = null;
        var kernel = new Kernel();
        kernel.FunctionInvocationFilters.Add(new ToolArgumentFilter());
        var function = KernelFunctionFactory.CreateFromMethod(
            (int hours, bool? includeLinks) => { count = hours; flag = includeLinks; }, functionName: "check");

        await kernel.InvokeAsync(function, new KernelArguments { ["hours"] = Json("48"), ["includeLinks"] = Json("true") });

        count.Should().Be(48);
        flag.Should().BeTrue();
    }

    [Fact]
    public async Task ArgumentsThatAreNotJson_AreLeftAlone()
    {
        object? seen = null;
        var kernel = new Kernel();
        kernel.FunctionInvocationFilters.Add(new ToolArgumentFilter());
        var function = KernelFunctionFactory.CreateFromMethod((string text) => { seen = text; }, functionName: "echo");

        await kernel.InvokeAsync(function, new KernelArguments { ["text"] = "plain" });

        seen.Should().Be("plain");
    }
}
