using KnowledgeAssistant.Infrastructure;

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
    public void ResolveExecutableKeepsAnExplicitNonDefaultPath()
    {
        Assert.Equal("custom-opencode", OpenCodeCliClient.ResolveExecutable("custom-opencode"));
    }
}
