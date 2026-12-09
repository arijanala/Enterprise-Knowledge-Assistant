using KnowledgeAssistant.Infrastructure;
using System.Text.Json;

namespace KnowledgeAssistant.UnitTests;

public sealed class OpenCodeCliClientTests
{
    [Fact]
    public void ParseExtractsOnlyFinalTextEvents()
    {
        const string output = """
            {"type":"step_start","part":{"type":"step-start"}}
            {"type":"text","part":{"type":"text","text":"Hello"}}
            not json
            {"type":"text","part":{"type":"tool","text":"ignore me"}}
            {"type":"text","part":{"type":"text","text":"world"}}
            """;

        Assert.Equal("Hello\nworld", OpenCodeCliClient.ParseOpenCodeJsonOutput(output));
    }

    [Fact]
    public void ParseReturnsEmptyWhenNoTextEventsExist()
    {
        const string output = """
            {"type":"step_start"}
            {"type":"tool","part":{"type":"tool","text":"not an answer"}}
            """;

        Assert.Equal("", OpenCodeCliClient.ParseOpenCodeJsonOutput(output));
    }

    [Fact]
    public void ParseIgnoresMalformedJsonLines()
    {
        Assert.Equal("ok", OpenCodeCliClient.ParseOpenCodeJsonOutput(
            "{\"type\":\"text\",\"part\":{\"type\":\"text\",\"text\":\"ok\"}}\n{\"broken\":"));
    }

    [Theory]
    [InlineData("free usage limit reached", 429)]
    [InlineData("HTTP 429 rate limit", 429)]
    [InlineData("AI_APIAuthError: unauthorized", 503)]
    [InlineData("AI_APICallError: upstream failed", 502)]
    public void DetectProviderFailureMapsKnownFailures(string stderr, int expectedStatus)
    {
        var detected = OpenCodeCliClient.DetectProviderFailure(stderr);

        Assert.NotNull(detected);
        Assert.Equal(expectedStatus, detected.Value.StatusCode);
    }

    [Fact]
    public void DetectProviderFailureReturnsNullForUnrecognisedOutput()
    {
        Assert.Null(OpenCodeCliClient.DetectProviderFailure("some unrelated diagnostic"));
    }

    [Fact]
    public void DetectOutputFailureMapsProviderErrorsWrittenToStandardOutput()
    {
        const string output = """
            {"type":"step_start","part":{"type":"step-start"}}
            {"type":"error","error":{"type":"provider.free-limit","message":"Free usage limit reached.","status":429}}
            """;

        var detected = OpenCodeCliClient.DetectOutputFailure(output);

        Assert.NotNull(detected);
        Assert.Equal(429, detected.Value.StatusCode);
    }

    [Fact]
    public void DetectOutputFailureReturnsNullForNormalJsonlOutput()
    {
        const string output = """
            {"type":"step_start"}
            {"type":"text","part":{"type":"text","text":"ok"}}
            """;

        Assert.Null(OpenCodeCliClient.DetectOutputFailure(output));
    }

    [Fact]
    public void ToolRestrictedConfigKeepsExactlyOneInertToolEnabled()
    {
        using var config = JsonDocument.Parse(OpenCodeCliClient.CreateToolRestrictedConfig("rag-test"));
        var permissions = config.RootElement
            .GetProperty("agents")
            .GetProperty("rag-test")
            .GetProperty("permissions")
            .EnumerateArray()
            .ToArray();

        // The last matching rule wins. A catch-all deny as the final rule removes every
        // tool, which the free provider rejects with a synthetic HTTP 429.
        Assert.Equal("deny", permissions[0].GetProperty("effect").GetString());
        Assert.All(permissions[..^1], rule => Assert.Equal("deny", rule.GetProperty("effect").GetString()));
        Assert.Equal("allow", permissions[^1].GetProperty("effect").GetString());

        var allowed = Assert.Single(permissions, rule => rule.GetProperty("effect").GetString() == "allow");
        Assert.Equal("read", allowed.GetProperty("action").GetString());
        Assert.Equal("opencode.json", allowed.GetProperty("resource").GetString());
    }

    [Fact]
    public void ResolveExecutableKeepsAnExplicitNonDefaultPath()
    {
        Assert.Equal("custom-opencode", OpenCodeCliClient.ResolveExecutable("custom-opencode"));
    }
}
