using HVO.McpHub.Host;

if (args is ["--healthcheck"])
{
    return await HealthCheckCommand.RunAsync();
}

HubApplication.Build(WebApplication.CreateBuilder(args)).Run();
return 0;

public partial class Program;
