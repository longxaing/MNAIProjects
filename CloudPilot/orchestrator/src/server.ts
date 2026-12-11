import { createServer, type IncomingMessage } from "node:http";
import { timingSafeEqual } from "node:crypto";
import { mkdirSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { pathToFileURL } from "node:url";
import { ZodError } from "zod";
import { openSchema, resumeSchema, ProtocolError } from "./protocol.js";
import { WorkflowRuntime } from "./runtime.js";

async function body(request: IncomingMessage): Promise<unknown> {
  if (!request.headers["content-type"]?.startsWith("application/json"))
    throw new ProtocolError("Expected application/json.", 415);
  const chunks: Buffer[] = [];
  let length = 0;
  for await (const chunk of request) {
    length += chunk.length;
    if (length > 64 * 1024) throw new ProtocolError("Request exceeds 64 KB.", 413);
    chunks.push(Buffer.from(chunk));
  }
  try { return JSON.parse(Buffer.concat(chunks).toString("utf8")); }
  catch { throw new ProtocolError("Invalid JSON.", 400); }
}

export function createHarnessServer(runtime: WorkflowRuntime, apiKey: string) {
  if (!/^[A-Za-z0-9_+/=-]{32,}$/.test(apiKey)) throw new Error("HARNESS_API_KEY must contain at least 32 ASCII token characters.");
  return createServer(async (request, response) => {
    response.setHeader("Content-Type", "application/json");
    response.setHeader("Cache-Control", "no-store");
    try {
      if (request.method === "GET" && request.url === "/health") {
        response.end(JSON.stringify({ status: "ready" })); return;
      }
      const supplied = Buffer.from(request.headers.authorization ?? "");
      const expected = Buffer.from(`Bearer ${apiKey}`);
      if (supplied.length !== expected.length || !timingSafeEqual(supplied, expected))
        throw new ProtocolError("Unauthorized.", 401);
      let result: unknown;
      if (request.method === "GET" && request.url === "/v1/workflows") result = runtime.registry.catalog();
      else if (request.method === "POST" && request.url === "/v1/open") result = await runtime.open(openSchema.parse(await body(request)));
      else if (request.method === "POST" && request.url === "/v1/resume") result = await runtime.resume(resumeSchema.parse(await body(request)));
      else throw new ProtocolError("Not found.", 404);
      response.end(JSON.stringify(result));
    } catch (error) {
      response.statusCode = error instanceof ProtocolError ? error.statusCode : error instanceof ZodError ? 400 : 500;
      response.end(JSON.stringify({ error: error instanceof ProtocolError ? error.message
        : error instanceof ZodError ? "Invalid request schema." : "Workflow execution failed; inspect the checkpoint before retrying." }));
    }
  });
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  const apiKey = process.env.HARNESS_API_KEY ?? "";
  if (!/^[A-Za-z0-9_+/=-]{32,}$/.test(apiKey)) throw new Error("HARNESS_API_KEY must contain at least 32 ASCII token characters.");
  const path = resolve(process.env.HARNESS_DB_PATH ?? "data/harness.sqlite");
  mkdirSync(dirname(path), { recursive: true });
  const runtime = new WorkflowRuntime(path);
  const server = createHarnessServer(runtime, apiKey);
  const port = Number(process.env.HARNESS_PORT ?? 5126);
  if (!Number.isInteger(port) || port < 1 || port > 65535) throw new Error("Invalid HARNESS_PORT.");
  server.requestTimeout = 30_000;
  server.listen(port, process.env.HARNESS_HOST ?? "127.0.0.1", () => {
    process.stdout.write(`LangGraph harness listening on port ${port}.\n`);
  });
  const close = () => { server.close(() => { runtime.close(); }); };
  process.once("SIGINT", close);
  process.once("SIGTERM", close);
}
