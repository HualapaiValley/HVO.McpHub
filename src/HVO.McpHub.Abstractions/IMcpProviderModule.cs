namespace HVO.McpHub.Abstractions;

public interface IMcpProviderModule
{
    string Name { get; }

    IReadOnlyCollection<string> RequiredScopes { get; }
}
