# Connect an MCP client

Use the instance’s public HTTPS URL with `/api/mcp` appended. hostingaffe
includes the OAuth server in its own image. Add the URL to the client, sign in
with your existing hostingaffe account, then review and approve the connection.

## Connect

| Client | Setup |
| --- | --- |
| Claude Desktop | Under **Customize → Connectors**, add a custom web connector. Enter the MCP URL, choose sign-in and connect. Claude’s cloud must be able to reach the URL. [Claude connector guide](https://support.claude.com/en/articles/11175166-get-started-with-custom-connectors-using-remote-mcp) |
| Claude Code | Run `claude mcp add --transport http hostingaffe https://hosts.example.org/api/mcp`. In Claude Code, open `/mcp`, select hostingaffe and authenticate. |
| Codex | Run `codex mcp add hostingaffe --url https://hosts.example.org/api/mcp`. Follow the login prompt, or run `codex mcp login hostingaffe`. |

Replace `hosts.example.org` with your own host. Client registration happens
automatically. For published client identities, hostingaffe reads the official
client metadata over outbound HTTPS from `claude.ai` or `chatgpt.com`. It also
supports dynamic registration entirely at the instance. If outbound HTTPS is
restricted, choose automatic registration in Claude Desktop or use
`codex mcp login hostingaffe --oauth-client-registration dcr` in Codex.

The consent screen shows the application, its callback and the
permissions it requested. The base scope `hostingaffe.mcp` allows reading and
writing as the signed-in user. `hostingaffe.credentials` additionally permits
credential issuance and changes granting lasting account access. Administrator
operations still require a local administrator.

## Enable the endpoint

Set the instance's canonical origin in `deploy/.env` and apply it:

```dotenv
HOSTINGAFFE_PUBLIC_URL=https://hosts.example.org
```

```sh
docker compose -f deploy/docker-compose.yml up -d
```

If your instance already has a public HTTPS URL configured, upgrading enables
MCP. Route the whole origin to hostingaffe, including `/api/mcp`, `/api/oauth/`,
the browser sign-in page and `/.well-known/`. Terminate TLS at the proxy, keep
the backend port private, and preserve the Authorization, WWW-Authenticate and
MCP headers. Set `HOSTINGAFFE_TRUSTED_PROXY` to your reverse proxy and have it
send the original scheme in `X-Forwarded-Proto` for secure browser cookies.
See [Operating an instance](operations.md).

Verify discovery without credentials:

```sh
curl -i -X POST https://hosts.example.org/api/mcp
curl -fsS https://hosts.example.org/.well-known/oauth-protected-resource/api/mcp
curl -fsS https://hosts.example.org/.well-known/oauth-authorization-server
```

Expect a `401` Bearer challenge followed by two public JSON documents. The
first names the instance as its authorization server. The second gives the
client its registration, authorization and token endpoints.

## Make a first call

Ask the client to call `read_me`, then `list_machines`.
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

A `401` means the access token expired or access was revoked. Reconnect in the
client if refresh fails. A `403` with `insufficient_scope` identifies the
additional permission the client needs. Deactivating a hostingaffe user denies
subsequent MCP access under that identity.

The protocol and its delegated authorization flow are documented in the
[MCP specification](https://modelcontextprotocol.io/specification/2026-07-28)
and its [authorization chapter](https://modelcontextprotocol.io/specification/2026-07-28/basic/authorization).
