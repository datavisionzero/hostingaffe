using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Hostingaffe.Api.Http;

/// <summary>Publish the named record operations as tools with the same contract the CLI uses.</summary>
public static class McpTools
{
    // An API addition requires an explicit decision before a delegated client gets it.
    // Credential issuance also needs a second scope that the authorization server grants explicitly.
    private static readonly HashSet<string> Operations = new(
        """
        ReadVersion ReadMe RenameUser RequestEmailChange
        ListUsers CreateUser ResendInvitation DeactivateUser ReactivateUser ChangeUserAdministrator
        CreateAgent ListAgents RenameAgent RevokeAgent CreateToken ListTokens RevokeToken
        ReadHostingMap ReadInstallationMap Search ReadHistory Import ExportRecord
        DiffMachineFile DiffInstallationFile CheckPageLinks
        ListProviders CreateProvider ReadProvider ChangeProvider DeleteProvider ReadProviderHistory RestoreProvider
        ListMachines CreateMachine ReadMachine ChangeMachine DeleteMachine ReadMachineContext ReadMachineHistory RestoreMachine
        IssueMachineToken ReadMachineToken RevokeMachineToken ListReports ReadLatestReport ReadReport
        ListSoftware CreateSoftware ReadSoftware ChangeSoftware DeleteSoftware ReadSoftwareHistory RestoreSoftware
        ListInstallations CreateInstallation ReadInstallation ChangeInstallation DeleteInstallation
        ReadInstallationHistory RestoreInstallation PurgeInstallation
        ListMachineFiles CreateMachineFile ReadMachineFile WriteMachineFile DeleteMachineFile RestoreMachineFile
        ReadMachineFileRevisions ReadMachineFileHistory
        ListInstallationFiles CreateInstallationFile ReadInstallationFile WriteInstallationFile DeleteInstallationFile
        RestoreInstallationFile ReadInstallationFileRevisions ReadInstallationFileHistory
        ListDeployments RecordDeployment ReadDeployment CorrectDeployment DeleteDeployment ReadDeploymentHistory RestoreDeployment
        ListPages CreatePage ReadPage ChangePage DeletePage ReadPageHistory RestorePage
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);

    public static bool RequiresCredentialScope(string? name) =>
        ReturnsSecret(name) || name is "create_user" or "change_user_administrator" or "reactivate_user"
            or "resend_invitation" or "request_email_change";

    private static bool ReturnsSecret(string? name) =>
        name is "create_agent" or "create_token" or "issue_machine_token";

    public static IMcpServerBuilder WithHostingaffeTools(this IMcpServerBuilder builder)
    {
        using var contract = typeof(McpTools).Assembly.GetManifestResourceStream("Hostingaffe.Mcp.OpenApi.json")
            ?? throw new InvalidOperationException("The hostingaffe OpenAPI contract is missing.");
        var document = JsonNode.Parse(contract)!;
        var schemas = document["components"]!["schemas"]!.AsObject();
        var tools = new List<McpServerTool>();
        foreach (var (path, methods) in document["paths"]!.AsObject())
        {
            foreach (var (method, operation) in methods!.AsObject())
            {
                var id = (string)operation!["operationId"]!;
                if (Operations.Contains(id))
                {
                    tools.Add(CreateTool(id, method.ToUpperInvariant(), path, operation, schemas));
                }
            }
        }

        if (tools.Count != Operations.Count)
        {
            throw new InvalidOperationException("An MCP operation is missing from the hostingaffe API contract.");
        }

        return builder.WithTools(tools);
    }

    private static McpApiTool CreateTool(string id, string method, string path, JsonNode operation, JsonObject schemas)
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        var arguments = new List<McpArgument>();
        foreach (var parameter in operation["parameters"]?.AsArray() ?? [])
        {
            var name = (string)parameter!["name"]!;
            var location = (string)parameter["in"]!;
            properties[name] = parameter["schema"]!.DeepClone();
            arguments.Add(new(name, location, (string)parameter["schema"]!["type"]!));
            if ((bool?)parameter["required"] == true || (id, name) is ("PurgeInstallation", "confirm") or ("Search", "q"))
            {
                required.Add(name);
            }
        }

        if (operation["requestBody"]?["content"]?["application/json"]?["schema"] is { } body)
        {
            // The page patch has a custom JSON converter. Its accepted names match a new page,
            // including the distinction between an omitted body/anchor and an explicit null.
            properties["body"] = Expand(id == "ChangePage" ? schemas["CreatePageRequest"]! : body, schemas);
            required.Add("body");
            arguments.Add(new("body", "body", "object"));
        }

        if (operation["responses"]?["412"] is not null)
        {
            var file = method == "PUT";
            properties["if_match"] = new JsonObject
            {
                ["type"] = file ? "integer" : "string",
                ["description"] = file ? "The file revision last read." : "The updated_at timestamp last read."
            };
            arguments.Add(new("if_match", "header", file ? "integer" : "string"));
        }

        var toolName = JsonNamingPolicy.SnakeCaseLower.ConvertName(id);
        bool issuesCredential = ReturnsSecret(toolName);
        if (method != "GET" && !issuesCredential)
        {
            properties["idempotency_key"] = new JsonObject
            {
                ["type"] = "string",
                ["maxLength"] = IdempotencyMiddleware.MaximumKeyLength,
                ["description"] = "Reuse the same key when retrying the same write."
            };
            arguments.Add(new("idempotency_key", "header", "string"));
        }

        var schema = new JsonObject { ["type"] = "object", ["properties"] = properties, ["additionalProperties"] = false };
        if (required.Count > 0) schema["required"] = required;

        var tool = new Tool
        {
            Name = toolName,
            Description = (string)operation["summary"]! + (RequiresCredentialScope(toolName)
                ? $" Requires the additional OAuth scope {McpOAuth.CredentialScope} to grant lasting access."
                : string.Empty) + (issuesCredential ? " The result contains a bearer secret." : string.Empty),
            InputSchema = JsonSerializer.SerializeToElement(schema),
            Annotations = new ToolAnnotations
            {
                ReadOnlyHint = method == "GET",
                DestructiveHint = method is "DELETE" or "PUT" or "PATCH" || id is "PurgeInstallation" or "DeactivateUser" or "ResendInvitation" or "IssueMachineToken",
                OpenWorldHint = id is "CreateUser" or "ResendInvitation" or "RequestEmailChange"
            }
        };
        return new McpApiTool(tool, id, method, path, arguments);
    }

    // OpenAPI component references have no meaning in a standalone MCP schema.
    // Inline the request-only components and retain their fields, enums and formats.
    private static JsonNode? Expand(JsonNode? node, JsonObject schemas)
    {
        if (node is JsonArray array)
        {
            return new JsonArray([.. array.Select(item => Expand(item, schemas))]);
        }

        if (node is not JsonObject obj) return node?.DeepClone();
        if (obj["$ref"] is { } reference)
        {
            return Expand(schemas[((string)reference)!.Split('/')[^1]]!, schemas);
        }

        var result = new JsonObject();
        foreach (var (name, value) in obj)
        {
            // Nullable positional constructor parameters appear as required in the REST
            // document even though the endpoint accepts their omission (notably for import).
            if (name == "required" && value is JsonArray fields)
            {
                var required = new JsonArray();
                foreach (var field in fields)
                {
                    var property = obj["properties"]?[(string)field!];
                    if (property?["type"] is not JsonArray && property?["oneOf"] is null) required.Add(field!.DeepClone());
                }

                if (required.Count > 0) result[name] = required;
            }
            else
            {
                // An enum component can itself already admit null. The nullable wrapper
                // still admits null when both alternatives describe it.
                result[name == "oneOf" ? "anyOf" : name] = Expand(value, schemas);
            }
        }

        return result;
    }
}

internal sealed record McpArgument(string Name, string Location, string Type);
