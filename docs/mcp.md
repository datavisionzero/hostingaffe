# Connect an MCP client

Use the instance’s public HTTPS URL with `/api/mcp` appended. hostingaffe
includes the OAuth server in its own image. Add the URL to the client, sign in
with your existing hostingaffe account, then review and approve the connection.

## Connect

| Client | Setup |
| --- | --- |
| ChatGPT web | In **Plugins → + → Add custom MCP server**, enter the public MCP URL, select OAuth, approve access and install the plugin. Select it with `@` in a new chat. The setup option depends on your plan and workspace permissions. [Custom MCP connections in ChatGPT](https://help.openai.com/en/articles/12584461-connecting-custom-mcp-servers-in-chatgpt) |
| Claude Desktop | Under **Customize → Connectors**, add a custom web connector. Enter the MCP URL, choose sign-in and connect. Claude’s cloud must be able to reach the URL. [Claude connector guide](https://support.claude.com/en/articles/11175166-get-started-with-custom-connectors-using-remote-mcp) |
| Claude Code | Run `claude mcp add --transport http hostingaffe https://hosts.example.org/api/mcp`. In Claude Code, open `/mcp`, select hostingaffe and authenticate. |
| Codex | Run `codex mcp add hostingaffe --url https://hosts.example.org/api/mcp`. Follow the login prompt, or run `codex mcp login hostingaffe`. |

Replace `hosts.example.org` with your own host. Client registration happens
automatically. New ChatGPT connections use `https://chatgpt.com/oauth/client.json` and return
to `https://chatgpt.com/connector_platform_oauth_redirect`. Codex has a separate
client identity. Both clients can also use their callback-specific identities
for this instance. For published client identities, hostingaffe reads the official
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

On MCP revision `2026-07-28`, `server/discover` advertises the
[`io.modelcontextprotocol/skills` extension](https://skills.extensions.modelcontextprotocol.io/).
After signing in, a client that supports the extension can find
`hostingaffe-record` with `skills/list`, get its manifest with `skills/get`,
and read `skill://hostingaffe-record/SKILL.md` with `resources/read`.
The skill guides the client through finding an installation, tracing changes
and recording verified deployments. Tools can also be called directly.

For Codex CLI sessions using a ChatGPT app connection, see the
[Codex skill setup](skills.md#codex-cli-with-a-connected-app).

Tools cover the provider and machine maps, software, installations, deployments,
files and their revisions, pages, search, history, reports, bulk import and
identity management. To record a page, for example, call `create_page` with
`{"body":{"slug":"operations","title":"Operations","body":"Check the machine context first."}}`.
Pass a stable `idempotency_key` to retry a record write. For guarded edits use
the advertised `if_match` with the revision or `updated_at` you read. A stale
write returns the same problem details as the REST API.

Credential-issuing tools return the bearer secret once and have no replay key.
Revoke issued credentials separately when removing access.

## CLI operations in MCP

The tool names in a row follow the order of the CLI verbs. Command aliases
such as `ha inst` use the same tools. `tools/list` supplies the exact argument
schemas, including the distinction between an omitted field and an explicit
empty value. File contents, notes and Markdown travel as text arguments.

| CLI operation | MCP tool or equivalent |
| --- | --- |
| `machine list/view/add/set/delete/restore/history/context` | `list_machines`, `read_machine`, `create_machine`, `change_machine`, `delete_machine`, `restore_machine`, `read_machine_history`, `read_machine_context` |
| `machine add --file` | `import` with the parsed JSON document |
| `machine token show/issue/revoke` | `read_machine_token`, `issue_machine_token` (including rotation), `revoke_machine_token` |
| `provider list/view/add/set/delete/restore/history/machines` | `list_providers`, `read_provider`, `create_provider`, `change_provider`, `delete_provider`, `restore_provider`, `read_provider_history`, `list_machines` filtered by provider (include retired machines) |
| `software list/view/add/set/delete/restore/history` | `list_software`, `read_software`, `create_software`, `change_software`, `delete_software`, `restore_software`, `read_software_history` |
| `installation list/view/add/set/delete/restore/history/purge` | `list_installations`, `read_installation`, `create_installation`, `change_installation`, `delete_installation`, `restore_installation`, `read_installation_history`, `purge_installation` (supply the confirmation key) |
| `deployment KEY --version`; `deployment list/view/set/delete/restore/history` | `record_deployment`; `list_deployments`, `read_deployment`, `correct_deployment`, `delete_deployment`, `restore_deployment`, `read_deployment_history` |
| `files list/get/revisions/diff/delete/restore/history` | For machine files use `list_machine_files`, `read_machine_file`, `read_machine_file_revisions`, `diff_machine_file`, `delete_machine_file`, `restore_machine_file`, `read_machine_file_history`. Substitute `installation` for `machine` for an installation's files. |
| `files put` | `write_machine_file` or `write_installation_file`. On a missing path, create with `create_machine_file` or `create_installation_file` if content was supplied and the write had no revision guard. |
| `page list/view/add/set/rename/delete/restore/history/check` | `list_pages`, `read_page`, `create_page`, `change_page`, `change_page` with a new body field `slug`, `delete_page`, `restore_page`, `read_page_history`, `check_page_links` |
| `search`; `history` | `search`; `read_history`. For a time window, page with the last result's `cursor` as `before` until the cutoff. |
| `report show/list` | `read_latest_report`, `read_report` for a numbered report, `list_reports` |
| `export --dir` | `export_record` returns the URL of a ZIP with the CLI directory structure and importable `export.json`. Open the URL in a browser signed in to the instance. The download checks access on each request. |
| `me`; `me email` | `read_me`, `request_email_change` |
| `user create/list/resend/deactivate/reactivate/administrator` | `create_user`, `list_users`, `resend_invitation`, `deactivate_user`, `reactivate_user`, `change_user_administrator` |
| `agent create/list/view/rename/revoke` | `create_agent`, `list_agents`, select the matching id or name from `list_agents`, `rename_agent`, `revoke_agent` |
| `token create/list/revoke` | `create_token`, `list_tokens`, `revoke_token` |
| `version`; `status` | `read_version` gives the instance version. `read_me` gives the delegated identity. Each client knows its own version and connection settings. |
| `login/logout` | Connect or disconnect in the MCP client's OAuth settings. |
| `files sync`; `report collect/send`; `me set` | Host filesystem, machine-token and agent-identity operations, respectively. Run these with `ha` as described below. |

For the last change to an installation file, call `diff_installation_file`
with `{"key":"wiki","path":"etc/app.conf"}`. Add integer `from` and `to` to
choose revisions. `check_page_links` takes an optional `slug` and returns
the page, text and destination of each broken record link.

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
