using HVO.McpHub.Host;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;

namespace HVO.McpHub.Tests;

internal sealed class PrivateListenerStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use((context, following) =>
        {
            context.Features.Set(ListenerBoundary.Private);
            return following(context);
        });

        next(app);
    };
}
