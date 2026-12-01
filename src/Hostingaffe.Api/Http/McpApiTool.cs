using System.Text;
using System.Text.Json;
using Hostingaffe.Application.Acts;
using Hostingaffe.Application.Ports;
using Hostingaffe.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Hostingaffe.Api.Http;

/// <summary>
/// Dispatch a tool to a fixed endpoint in this process. The MCP request supplies the caller
/// and request scope. Only declared arguments become route values, query values, headers or JSON.
/// </summary>
internal sealed class McpApiTool(
    Tool tool, string operation, string method, string path, IReadOnlyList<McpArgument> arguments) : McpServerTool
{
    public override Tool ProtocolTool => tool;
    public override IReadOnlyList<object> Metadata => [];

    public override async ValueTask<CallToolResult> InvokeAsync(
        RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken = default)
    {
        var outer = request.Services?.GetRequiredService<IHttpContextAccessor>().HttpContext;
        if (outer?.Features.Get<Caller>() is not { } caller || outer.User.Identity?.IsAuthenticated != true)
        {
            throw new InvalidOperationException("An MCP tool requires an authenticated hostingaffe caller.");
        }

        var services = outer.RequestServices;
        var endpoint = services.GetRequiredService<EndpointDataSource>().Endpoints
            .Single(candidate => candidate.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName == operation);
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            User = outer.User,
            RequestAborted = cancellationToken
        };
        context.SetEndpoint(endpoint);
        context.Features.Set(caller);
        await using var response = new MemoryStream();
        context.Response.Body = response;
        try
        {
            if (McpTools.RequiresCredentialScope(tool.Name) && !McpOAuth.HasCredentialScope(outer.User))
            {
                throw new Refusal(RefusalCode.Forbidden, $"This operation requires the {McpOAuth.CredentialScope} scope.");
            }

            Bind(request.Params?.Arguments, context.Request);
            var authorization = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>();
            var policy = await AuthorizationPolicy.CombineAsync(services.GetRequiredService<IAuthorizationPolicyProvider>(), authorization);
            if (policy is not null && (policy.AuthenticationSchemes.Count != 0 ||
                !(await services.GetRequiredService<IAuthorizationService>().AuthorizeAsync(context.User, context, policy)).Succeeded))
            {
                throw new Refusal(RefusalCode.Forbidden, "The identity may not invoke this operation.");
            }

            if (endpoint.Metadata.GetMetadata<BodyLimit>() is { } limit && context.Request.ContentLength > limit.Bytes)
            {
                throw new Refusal(RefusalCode.TooLarge, $"This operation takes a body of at most {limit.Bytes} bytes.");
            }

            var dispatch = new IdempotencyMiddleware(endpoint.RequestDelegate!, services.GetRequiredService<TimeProvider>());
            await dispatch.InvokeAsync(context);
        }
        catch (Refusal refusal)
        {
            await Problems.WriteAsync(context, refusal);
        }
        catch (BadHttpRequestException)
        {
            await Problems.WriteAsync(context, Refusal.Validation("arguments", "A value could not be read as the declared type."));
        }

        var failed = context.Response.StatusCode >= 400;
        var text = response.Length == 0
            ? failed ? $"The API refused the request (HTTP {context.Response.StatusCode})." : "Done."
            : Encoding.UTF8.GetString(response.ToArray());
        return new CallToolResult { Content = [new TextContentBlock { Text = text }], IsError = failed };
    }

    private void Bind(IDictionary<string, JsonElement>? values, HttpRequest http)
    {
        values ??= new Dictionary<string, JsonElement>();
        var schema = tool.InputSchema;
        foreach (var name in values.Keys)
        {
            if (!schema.GetProperty("properties").TryGetProperty(name, out _))
            {
                throw Refusal.Validation(name, "Unknown tool argument.");
            }
        }

        if (schema.TryGetProperty("required", out var required))
        {
            foreach (var field in required.EnumerateArray())
            {
                var name = field.GetString()!;
                if (!values.ContainsKey(name)) throw Refusal.Validation(name, "This argument is required.");
            }
        }

        http.Method = method;
        var requestPath = path;
        foreach (var argument in arguments)
        {
            if (!values.TryGetValue(argument.Name, out var value)) continue;
            var scalar = argument.Type switch
            {
                "string" when value.ValueKind == JsonValueKind.String => value.GetString()!,
                "integer" when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _) => value.GetRawText(),
                "boolean" when value.ValueKind is JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
                "object" when value.ValueKind == JsonValueKind.Object => value.GetRawText(),
                _ => throw Refusal.Validation(argument.Name, $"Expected a JSON {argument.Type}.")
            };
            switch (argument.Location)
            {
                case "path":
                    http.RouteValues[argument.Name] = scalar;
                    requestPath = requestPath.Replace("{" + argument.Name + "}", Uri.EscapeDataString(scalar), StringComparison.Ordinal);
                    break;
                case "query":
                    http.QueryString = http.QueryString.Add(argument.Name, scalar);
                    break;
                case "header":
                    http.Headers[argument.Name == "if_match" ? "If-Match" : IdempotencyMiddleware.Header] = scalar;
                    break;
                case "body":
                    if (operation == "ChangePage")
                    {
                        ValidatePagePatch(value, http);
                    }
                    var bytes = Encoding.UTF8.GetBytes(scalar);
                    http.Body = new MemoryStream(bytes, writable: false);
                    http.ContentLength = bytes.Length;
                    http.ContentType = "application/json";
                    http.HttpContext.Features.Set<IHttpRequestBodyDetectionFeature>(new JsonBody());
                    break;
            }
        }

        http.Path = requestPath;
    }

    // The REST patch converter distinguishes absent fields from explicit null. It also
    // interprets non-text as null, which would clear stored Markdown on malformed input.
    // Check the typed page schema before handing the original patch to that converter.
    private void ValidatePagePatch(JsonElement value, HttpRequest http)
    {
        var fields = tool.InputSchema.GetProperty("properties").GetProperty("body").GetProperty("properties");
        foreach (var field in value.EnumerateObject())
        {
            if (!fields.TryGetProperty(field.Name, out _))
                throw Refusal.Validation(field.Name, "Unknown page field.");
        }
        try
        {
            var options = http.HttpContext.RequestServices.GetRequiredService<IOptions<JsonOptions>>().Value;
            value.Deserialize<CreatePageRequest>(options.SerializerOptions);
        }
        catch (JsonException invalid)
        {
            throw Refusal.Validation(invalid.Path ?? "body", "The page field has the wrong type or value.");
        }
    }

    private sealed class JsonBody : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }
}
