# Remote MCP uses delegated access

Vision §15.5 left writes open. A client reading a runbook may also need to
correct it or record a deployment. The instance therefore exposes reads and
writes through Streamable HTTP at `/api/mcp`. The catalog specifies which REST
operations have a tool. Calls use the same local identity, application checks
and history as the REST API. Operations on the caller's filesystem belong to
the CLI.

The instance acts as an OAuth protected resource. Operators choose an
authorization server and bind subjects from that issuer to existing hostingaffe
users by UUID. The issuer handles login, consent, client registration, token
issuance and key rotation. This lets operators apply their existing login
policy and avoids giving MCP clients long-lived hostingaffe tokens on sign-in.

Discovery is the one exception to [ADR 0002](0002-the-api-lives-under-api.md):
RFC 9728 places the resource-specific metadata at
`/.well-known/oauth-protected-resource/api/mcp`. That address and the MCP
endpoint are enabled together. Existing installations can upgrade without
configuring an issuer or migrating their accounts.
