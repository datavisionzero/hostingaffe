import { spawn } from "node:child_process";
import { once } from "node:events";
import { readFile } from "node:fs/promises";
import { createInterface } from "node:readline";

const server = "codex_apps";
const uri = "skill://hostingaffe-record/SKILL.md";

async function configuredConnector() {
  const override = process.env.HOSTINGAFFE_CODEX_CONNECTOR_ID?.trim();
  if (override) return override;
  try {
    const file = new URL("../connector-id", import.meta.url);
    const id = (await readFile(file, "utf8")).trim();
    if (id) return id;
  } catch (error) {
    if (error.code !== "ENOENT") throw error;
  }
  throw new Error("Set HOSTINGAFFE_CODEX_CONNECTOR_ID or place the app ID in connector-id beside SKILL.md.");
}

async function readSkill(connectorId) {
  const child = spawn("codex", ["app-server", "--stdio"], {
    stdio: ["pipe", "pipe", "ignore"],
    windowsHide: true,
  });
  await once(child, "spawn");
  const lines = createInterface({ input: child.stdout })[Symbol.asyncIterator]();
  const timer = setTimeout(() => child.kill(), 45_000);
  let nextId = 0;

  function send(message) {
    child.stdin.write(JSON.stringify(message) + "\n");
  }

  async function request(method, params) {
    const id = ++nextId;
    send({ id, method, params });
    while (true) {
      const { value, done } = await lines.next();
      if (done) throw new Error("Codex closed the connection before replying.");
      const reply = JSON.parse(value);
      if (reply.id !== id) continue;
      if (reply.error) throw new Error(reply.error.message);
      return reply.result;
    }
  }

  try {
    await request("initialize", {
      clientInfo: { name: "hostingaffe-skill-reader", version: "1" },
      capabilities: { experimentalApi: true },
    });
    send({ method: "initialized" });

    const links = new Set();
    let cursor;
    do {
      const page = await request("mcpServerStatus/list", {
        serverName: server, connectorId, detail: "toolsAndAuthOnly", cursor,
      });
      for (const entry of page.data) {
        for (const tool of Object.values(entry.tools)) {
          const meta = tool._meta;
          if (meta?.connector_id === connectorId && meta.link_id) links.add(meta.link_id);
        }
      }
      cursor = page.nextCursor;
    } while (cursor);

    const linkId = process.env.HOSTINGAFFE_CODEX_LINK_ID || (links.size === 1 && [...links][0]);
    if (!links.size) throw new Error("No connected account found for the configured Hostingaffe app.");
    if (!links.has(linkId)) throw new Error("Set HOSTINGAFFE_CODEX_LINK_ID to one of this app's connected accounts.");
    const { contents } = await request("mcpServer/resource/read", {
      server, uri, target: { connectorId, linkId },
    });
    const file = contents.find(item => item.uri === uri && typeof item.text === "string");
    if (!file) throw new Error("Hostingaffe did not return the requested Markdown resource.");
    return file.text;
  } finally {
    clearTimeout(timer);
    child.stdin.end();
    child.kill();
  }
}

try {
  process.stdout.write(await readSkill(await configuredConnector()));
} catch (error) {
  console.error(error.message);
  process.exitCode = 1;
}
