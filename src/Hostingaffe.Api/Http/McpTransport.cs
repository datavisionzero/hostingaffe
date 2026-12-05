using Hostingaffe.Api.Hosting;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Extensions.Skills;
using ModelContextProtocol.Protocol;

namespace Hostingaffe.Api.Http;

public static class McpTransport
{
    public static void AddHostingaffeMcp(this IServiceCollection services)
    {
        var server = services.AddMcpServer(options =>
            options.ServerInfo = new Implementation { Name = "hostingaffe", Version = InstanceVersion.Value })
            .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
            .WithHostingaffeTools();
#pragma warning disable MCPEXP005 // The SDK marks the MCP Skills extension as experimental.
        server.WithSkillFromDirectory(Path.Combine(AppContext.BaseDirectory, "Skills", "hostingaffe-record"));
#pragma warning restore MCPEXP005
    }

    public static IEndpointConventionBuilder MapHostingaffeMcp(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapMcp(McpOAuth.Path)
            .RequireAuthorization(McpOAuth.Policy)
            .ExcludeFromDescription();

    // Validate even an unauthenticated request against the configured public origin.
    // Host and forwarded headers cannot establish which browser origins are trusted.
    public static void UseHostingaffeMcpOrigin(this IApplicationBuilder app)
    {
        var origin = app.ApplicationServices.GetRequiredService<McpOAuth>().Resource.GetLeftPart(UriPartial.Authority);
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            if (request.Path == McpOAuth.Path || request.Path == McpOAuth.Path + "/")
            {
                // Tool results can include a newly issued credential.
                context.Response.Headers.CacheControl = "no-store";
                if (request.Headers.TryGetValue("Origin", out var supplied)
                    && (supplied.Count != 1 || !string.Equals(supplied[0], origin, StringComparison.OrdinalIgnoreCase)))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }

                // The SPA fallback also matches GET. Keep every MCP method on this
                // side of that boundary, including the retired GET event stream.
                if (!HttpMethods.IsPost(request.Method))
                {
                    context.Response.Headers.Allow = "POST";
                    context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                    return;
                }
            }
            await next(context);
        });
    }
}
