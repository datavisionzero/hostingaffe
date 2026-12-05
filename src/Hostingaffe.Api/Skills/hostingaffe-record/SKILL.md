---
name: hostingaffe-record
description: Use the hostingaffe MCP tools to find what runs on a machine, trace a recorded change, or document an installation, configuration change or verified deployment.
---

# Work with the hostingaffe record

Resolve the user's machine, software or installation name to its immutable key with
`search` or the corresponding list tool. One software can have several installations.
If a requested change could apply to several, use their machine and environment
to clarify the target before writing.

## Find what runs where

Start with `read_machine_context` for the machine. Follow the relevant installation
and runbook pages with `read_installation` and `read_page`. For restart impact,
look at which installations need this one, including those on other machines.
For a question about a change, use `read_installation_history`, `list_deployments`
or `diff_installation_file` according to whether the user needs the edit, the
running version recorded at the time, or the actual file differences.

## Document a change

- For a new installation, resolve the machine and software first. Create the
  installation with the agreed key. Link its runbook page to the installation.
- Read the current record before editing. On a guarded edit, pass its
  `updated_at` as `if_match`. For a file, pass the integer revision you read.
  If the guard fails, re-read and reconcile the change. When editing a list
  such as ports or dependencies, include the entries that should stay.
- Store secret names and the paths where their values are kept. Keep the values
  out of file contents, pages and notes. For a retry of the same record write,
  reuse its `idempotency_key` where the tool supports one.
- A file write updates the record. Applying it on the machine requires host
  access and the installation's runbook. Call `record_deployment` once the
  running version has been verified on the host or confirmed by the operator.
  If only the intended configuration is known, describe what still needs verification.
- Read the affected record back. For a new installation, check that its runbook
  and any confirmed deployment appear in `read_machine_context`.
