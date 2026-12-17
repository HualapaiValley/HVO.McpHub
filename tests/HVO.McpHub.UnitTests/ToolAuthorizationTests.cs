using System.Security.Claims;
using HVO.McpHub.Host;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace HVO.McpHub.UnitTests;

public sealed class ToolAuthorizationTests
{
    [Fact]
    public async Task AToolWithoutScopeMetadataIsDeniedByTheCallFilter()
    {
        var tool = McpServerTool.Create(() => "must not run", new() { Name = "unmapped_tool" });
        var filter = new ToolAuthorization([], NullLogger<ToolAuthorization>.Instance, new HttpContextAccessor());
        await using var server = McpServer.Create(new StdioServerTransport("test"), new McpServerOptions());
        var context = new RequestContext<CallToolRequestParams>(server, new JsonRpcRequest { Method = "tools/call" },
            new CallToolRequestParams { Name = tool.ProtocolTool.Name })
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("azp", "test-client")], "test")),
            MatchedPrimitive = tool
        };

        var result = await filter.Authorize(context, (_, _) => throw new InvalidOperationException("Unexpected invocation."),
            CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Equal("insufficient_scope", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }
}
