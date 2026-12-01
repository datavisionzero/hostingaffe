# Remote MCP uses delegated access

Vision §15.5 left writes open. A client reading a runbook may also need to
correct it or record a deployment. The instance therefore exposes reads and
writes through Streamable HTTP at `/api/mcp`. The catalog specifies which REST
operations have a tool. Calls use the same local identity, application checks
and history as the REST API. Operations on the caller's filesystem belong to
the CLI.

The instance is both the OAuth authorization server and protected resource.
Adding its one public MCP URL should be enough to connect. Clients discover
the endpoints and register automatically. Users sign in to hostingaffe and
approve the requested scopes for the displayed client and callback address.
The authorization code is bound to the client, callback, resource and an S256
PKCE challenge. Token records live in the instance database. An OAuth access
token carries a local user's permissions only at the MCP endpoint.

Discovery is the one exception to [ADR 0002](0002-the-api-lives-under-api.md):
RFC 9728 places the resource-specific metadata at
`/.well-known/oauth-protected-resource/api/mcp`. The authorization server also
publishes metadata at `/.well-known/oauth-authorization-server`. The two
well-known addresses and MCP are enabled together when the operator sets
the public HTTPS origin.
