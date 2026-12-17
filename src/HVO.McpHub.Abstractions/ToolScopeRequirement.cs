namespace HVO.McpHub.Abstractions;

/// <summary>Declares the canonical HVO scopes that a caller must hold together to invoke a tool.</summary>
public sealed class ToolScopeRequirement
{
    public ToolScopeRequirement(string toolName, params string[] scopes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        ArgumentNullException.ThrowIfNull(scopes);
        if (scopes.Length == 0 || scopes.Any(scope => !HvoScopes.AllScopes.Contains(scope, StringComparer.Ordinal)))
        {
            throw new ArgumentException("A tool must require at least one canonical HVO scope.", nameof(scopes));
        }

        ToolName = toolName;
        Scopes = Array.AsReadOnly(scopes.Distinct(StringComparer.Ordinal).ToArray());
    }

    public string ToolName { get; }
    public IReadOnlyList<string> Scopes { get; }
}
