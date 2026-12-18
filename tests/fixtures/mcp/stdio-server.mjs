#!/usr/bin/env node
// A dependency-free MCP server over stdio (JSON-RPC 2.0, one message per line) for otomo's Docker tests (spec 13 §9.1).
// Tools: echo (read-only), env_length (length of an environment variable, never its value), fail (isError), slow.
import { createInterface } from "node:readline";

const supported = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];
const tools = [
  {
    name: "echo",
    description: "Echoes the text back.",
    inputSchema: { type: "object", properties: { text: { type: "string" } }, required: ["text"] },
    annotations: { readOnlyHint: true, openWorldHint: false },
  },
  {
    name: "env_length",
    description: "Returns the length of an environment variable of this process.",
    inputSchema: { type: "object", properties: { name: { type: "string" } }, required: ["name"] },
    annotations: { readOnlyHint: true },
  },
  {
    name: "fail",
    description: "Always fails.",
    inputSchema: { type: "object", properties: {} },
  },
];

const send = (message) => process.stdout.write(JSON.stringify(message) + "\n");
const reply = (id, result) => send({ jsonrpc: "2.0", id, result });
const error = (id, code, message) => send({ jsonrpc: "2.0", id, error: { code, message } });

function call(name, args) {
  switch (name) {
    case "echo":
      return { content: [{ type: "text", text: String(args?.text ?? "") }] };
    case "env_length":
      return { content: [{ type: "text", text: String((process.env[args?.name] ?? "").length) }] };
    case "fail":
      return { content: [{ type: "text", text: "It failed on purpose." }], isError: true };
    default:
      return null;
  }
}

createInterface({ input: process.stdin }).on("line", (line) => {
  if (!line.trim()) return;
  let message;
  try {
    message = JSON.parse(line);
  } catch {
    error(null, -32700, "Parse error");
    return;
  }
  const { id, method, params } = message;
  if (id === undefined) return; // notifications (initialized, cancelled, ...)
  switch (method) {
    case "initialize": {
      const requested = params?.protocolVersion;
      reply(id, {
        protocolVersion: supported.includes(requested) ? requested : supported[0],
        capabilities: { tools: { listChanged: false } },
        serverInfo: { name: "otomo-stdio-fixture", version: "1.0.0" },
      });
      break;
    }
    case "ping":
      reply(id, {});
      break;
    case "tools/list":
      reply(id, { tools });
      break;
    case "tools/call": {
      const result = call(params?.name, params?.arguments);
      if (result) reply(id, result);
      else error(id, -32602, `Unknown tool: ${params?.name}`);
      break;
    }
    default:
      error(id, -32601, `Method not found: ${method}`);
  }
});
process.stderr.write("otomo stdio fixture ready\n");
