---
name: hostingaffe-record
description: Use Hostingaffe's connected MCP tools to find what runs on a machine, trace a recorded change, or document an installation, configuration change or verified deployment in Codex CLI.
---

# Load the instance's workflow

Run `node "<this skill directory>/scripts/read-skill.mjs"`, resolving the
script path relative to this file. It reads `skill://hostingaffe-record/SKILL.md`
through the signed-in Hostingaffe app connection. Use the returned Markdown
as the workflow for the user's task. If the read fails, report the error.
