using HVO.McpHub.Abstractions;
using Xunit;

namespace HVO.McpHub.UnitTests;

public class HvoScopesTests
{
    [Fact]
    public void DcrAllowlistExcludesPrivilegedScopes()
    {
        Assert.DoesNotContain("hvo:roof:control", HvoScopes.DcrAllowedScopes);
        Assert.DoesNotContain("hvo:notify:urgent", HvoScopes.DcrAllowedScopes);
        Assert.Empty(HvoScopes.DcrAllowedScopes.Intersect(HvoScopes.PrivilegedScopes, StringComparer.Ordinal));
    }

    [Fact]
    public void AllScopesUseCanonicalFormat()
    {
        Assert.All(HvoScopes.AllScopes, scope => Assert.Matches(@"\Ahvo:[a-z]+:[a-z]+\z", scope));
    }

    [Fact]
    public void AllScopesHaveNoDuplicates()
    {
        Assert.Equal(HvoScopes.AllScopes.Count, HvoScopes.AllScopes.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void AllScopesEqualUnionOfDcrAllowedAndPrivilegedScopes()
    {
        var categorizedScopes = HvoScopes.DcrAllowedScopes.Union(HvoScopes.PrivilegedScopes, StringComparer.Ordinal);

        Assert.Equal(categorizedScopes.Order(StringComparer.Ordinal), HvoScopes.AllScopes.Order(StringComparer.Ordinal));
    }
}
