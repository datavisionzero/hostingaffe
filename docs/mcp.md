# Connect an MCP client

The remote MCP server ships in the hostingaffe image. An MCP client connects
directly to `https://hosts.example.org/api/mcp` using Streamable HTTP. It
gets its access token through your OAuth provider. Existing installations
have MCP disabled until the operator configures it.

## Configure the authorization server

1. Register the full public MCP URL as an OAuth resource. The issuer must
   support HTTPS OpenID Connect discovery and publish its signing keys there.
   Configure an asymmetrically signed JWT **access token** with header
   `typ: at+jwt`, a short expiry, and an `aud` containing the exact MCP URL.
   The issuer's `iss` value must match the configured issuer exactly.
2. Define the delegated scope `hostingaffe.mcp` for reading and updating the
   record. To let clients issue long-lived hostingaffe credentials or grant
   durable account access (invitations, reactivation, role or sign-in email
   changes), define `hostingaffe.credentials` as a separately consented
   additional scope. The access token carries granted scopes in the
   space-separated `scope` claim. Restrict these grants to delegated human
   sign-in and refresh. Use distinct subject identifiers for users and service
   clients. Include the OAuth `client_id` in the token.
3. Enable authorization code with S256 PKCE and support the MCP URL in the
   OAuth `resource` parameter at authorization and token exchange. Use your
   provider's supported client registration method. For a pre-registered
   client, copy its exact callback URL into the provider's registration and
   enter the issued client ID in the MCP client. For a confidential client,
   configure its secret in the client as well.
4. Obtain the stable `sub` the issuer uses for the intended user and client.
   As that user, run `ha me --json` to find the local `id`. Bind these two
   identifiers in the instance configuration. A mapped user acts with their
   current hostingaffe permissions, including administrator access if assigned.
   History entries carry that user's identity.

For a provider-specific example of registering the API resource and OAuth
client, see [Duende IdentityServer’s MCP guide](https://docs.duendesoftware.com/identityserver/ai/).

### Keycloak 26.8.2

The following configuration was tested with a public client over HTTPS,
including browser consent, code exchange and a successful `read_me` call.

1. Enable Keycloak's experimental `--features=resource-indicators`. In the
   realm, register a resource server client named `hostingaffe`. Set its
   `resource_url` client attribute to `https://hosts.example.org/api/mcp`
   using realm import or the Admin REST API. [Keycloak MCP guide](https://www.keycloak.org/securing-apps/mcp-authz-server)
2. Register the MCP client separately, for example as `assistant-client`.
   Enable Standard flow and Consent required, set the exact redirect URI,
   and require PKCE method `S256`. Set its `access.token.header.type.rfc9068`
   attribute to `true`. Add an Audience mapper with Included Client Audience
   set to `hostingaffe` and Add to access token enabled.
3. Assign `hostingaffe.mcp` as an optional client scope with Include in token
   scope and Display on consent screen enabled. Ensure the access token has
   the user's `sub` (Subject mapper). On this pre-registered client's dedicated
   scope, a Hardcoded claim mapper can supply the string `client_id` with
   value `assistant-client`. Enable Add to access token for that mapper.
4. Set `HOSTINGAFFE_MCP_ISSUER` to the realm issuer, for example
   `https://login.example.org/realms/operations`. Map the user's issued
   `sub` to their hostingaffe UUID as shown below.

## Enable the endpoint

Put the following in `deploy/.env`, substituting your origin, issuer and
identifiers. The JSON keys are issuer subjects and the values are local user
UUIDs. SMTP can be disabled.

```dotenv
HOSTINGAFFE_PUBLIC_URL=https://hosts.example.org
HOSTINGAFFE_MCP_ISSUER=https://login.example.org
HOSTINGAFFE_MCP_SUBJECTS='{"example-subject":"00000000-0000-4000-8000-000000000001"}'
```

Recreate the service to apply the configuration:

```sh
docker compose -f deploy/docker-compose.yml up -d
```

Keep the backend port private and terminate TLS at the proxy. Expose
`/api/mcp` and `/.well-known/oauth-protected-resource/api/mcp` through
the HTTPS reverse proxy. Preserve the Authorization, WWW-Authenticate and MCP
headers. A client on another server can connect directly; a browser making
cross-origin requests from JavaScript is subject to the endpoint's Origin
check.

Check the two public addresses before configuring the client:

```sh
curl -i -X POST https://hosts.example.org/api/mcp
curl -fsS https://hosts.example.org/.well-known/oauth-protected-resource/api/mcp
```

The first response should be `401` with a Bearer challenge containing the
metadata URL and scope. The second should return JSON whose `resource` is the
public MCP URL and whose `authorization_servers` names your issuer. An HTML
response usually means the proxy sent discovery to the web application.

## Make a first call

Add the remote server URL to the client, choose OAuth, and complete login and
consent in the browser. Ask the client to call `read_me`, then `list_machines`.
Use a key from the list with `read_machine_context`, for example
`{"key":"edge"}`. The catalog advertises the arguments for every tool.

Tools cover the provider and machine maps, software, installations, deployments,
files and their revisions, pages, search, history, reports, bulk import and
identity management. To record a page, for example, call `create_page` with
`{"body":{"slug":"operations","title":"Operations","body":"Check the machine context first."}}`.
Pass a stable `idempotency_key` to retry a record write. For guarded edits use
the advertised `if_match` with the revision or `updated_at` you read. A stale
write returns the same problem details as the REST API.

Credential-issuing tools return the bearer secret once and have no replay key.
Revoke issued credentials separately when removing access.

The CLI performs filesystem sync, export to disk and report collection on the
target host. Machine report submission still uses the dedicated machine token.
To report an agent’s harness metadata, use `ha me set` under that agent’s
identity. Browser login, recovery, local keychain operations and interactive
editing stay with their respective clients.

A `401` after login means the token or the account mapping was rejected. Check
its type, issuer, audience, expiry and subject against the settings. A `403`
with `insufficient_scope` identifies the grant the client needs. Remove a
subject binding and recreate the service to disconnect that subject, or
deactivate the local account to deny subsequent requests immediately.

The protocol and its delegated authorization flow are documented in the
[MCP specification](https://modelcontextprotocol.io/specification/2026-07-28)
and its [authorization chapter](https://modelcontextprotocol.io/specification/2026-07-28/basic/authorization).
