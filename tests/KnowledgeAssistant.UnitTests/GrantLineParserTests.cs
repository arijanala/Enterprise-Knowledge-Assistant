using KnowledgeAssistant.Ui.Services;

namespace KnowledgeAssistant.UnitTests;

public sealed class GrantLineParserTests
{
    [Fact]
    public void ParsesMixedGrantsAndNormalizesTypes()
    {
        var grants = GrantLineParser.Parse("""
            Group:engineering
            USER:11111111-1111-1111-1111-111111111111
            role:employee
            """);

        Assert.Equal(3, grants.Count);
        Assert.Equal("Group", grants[0].PrincipalType);
        Assert.Equal("engineering", grants[0].PrincipalId);
        Assert.Equal("User", grants[1].PrincipalType);
        Assert.Equal("Role", grants[2].PrincipalType);
    }

    [Fact]
    public void IgnoresBlankLinesCommentsAndDuplicates()
    {
        var grants = GrantLineParser.Parse("""

            # comment
            Group:engineering
            Group:engineering
            """);

        var grant = Assert.Single(grants);
        Assert.Equal("Group", grant.PrincipalType);
        Assert.Equal("engineering", grant.PrincipalId);
    }

    [Theory]
    [InlineData("engineering")]
    [InlineData("Team:engineering")]
    [InlineData("Group:")]
    [InlineData(":engineering")]
    public void RejectsMalformedLines(string text)
    {
        Assert.Throws<FormatException>(() => GrantLineParser.Parse(text));
    }

    [Fact]
    public void EmptyInputRevokesEveryGrant()
    {
        Assert.Empty(GrantLineParser.Parse(null));
        Assert.Empty(GrantLineParser.Parse("   "));
    }
}
