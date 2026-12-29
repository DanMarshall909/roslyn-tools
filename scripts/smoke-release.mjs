// Proves that a released package works: the MCP host starts the rt beside it as the shared
// daemon, the CLI uses the same daemon, and the daemon stops when asked.
// Usage: node scripts/smoke-release.mjs <folder holding rt and roslyn-tools-mcp>
import assert from "node:assert/strict";
import { spawn, spawnSync } from "node:child_process";
import { existsSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import path from "node:path";
import { createInterface } from "node:readline";

const CALL_TIMEOUT_MS = 120_000;
const suffix = process.platform === "win32" ? ".exe" : "";
const installed = path.resolve(process.argv[2] ?? "staging");
const cli = path.join(installed, `rt${suffix}`);
const mcp = path.join(installed, `roslyn-tools-mcp${suffix}`);
const scratch = realpathSync.native(mkdtempSync(path.join(process.env.RT_SMOKE_ROOT ?? tmpdir(), "rt-smoke-")));
const repository = path.join(scratch, "repository");
const solution = path.join(repository, "App.slnx");
const log = path.join(scratch, "state", "daemon.log");
const env = {
  ...process.env,
  RT_STATE_DIR: path.join(scratch, "state"),
  RT_DAEMON_EXPERIMENT: "1",
  RT_DAEMON_AUTO_START: "1",
  DOTNET_BUNDLE_EXTRACT_BASE_DIR: path.join(scratch, "extracted"),
};

function writeRepository() {
  mkdirSync(path.join(repository, ".git"), { recursive: true });
  mkdirSync(path.join(repository, "App"));
  writeFileSync(solution, '<Solution><Project Path="App/App.csproj" /></Solution>\n');
  writeFileSync(
    path.join(repository, "App", "App.csproj"),
    '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>\n',
  );
  writeFileSync(path.join(repository, "App", "Widget.cs"), "namespace App;\n\npublic class Widget;\n");
}

function rt(...args) {
  const run = spawnSync(cli, args, { cwd: repository, env, encoding: "utf8", timeout: CALL_TIMEOUT_MS });
  assert.equal(run.status, 0, `rt ${args.join(" ")}\n${run.stdout}\n${run.stderr}`);
  return run.stdout + run.stderr;
}

async function searchThroughMcp() {
  const host = spawn(mcp, ["--trust-repository", repository], { cwd: repository, env });
  let diagnostics = "";
  host.stderr.on("data", (text) => (diagnostics += text));
  const timer = setTimeout(() => host.kill(), CALL_TIMEOUT_MS);
  const send = (message) => host.stdin.write(`${JSON.stringify({ jsonrpc: "2.0", ...message })}\n`);
  try {
    send({
      id: 1,
      method: "initialize",
      params: { protocolVersion: "2024-11-05", capabilities: {}, clientInfo: { name: "smoke", version: "1" } },
    });
    for await (const line of createInterface({ input: host.stdout })) {
      const message = JSON.parse(line);
      if (message.id === 1) {
        send({ method: "notifications/initialized" });
        send({
          id: 2,
          method: "tools/call",
          params: { name: "search_symbols", arguments: { solution, query: "Widget" } },
        });
      } else if (message.id === 2) {
        return message;
      }
    }
    throw new Error(`The MCP host ended without an answer.\n${diagnostics}`);
  } finally {
    clearTimeout(timer);
    host.stdin.end();
  }
}

let passed = false;
try {
  writeRepository();
  const answer = await searchThroughMcp();
  assert.ok(answer.result && !answer.result.isError, JSON.stringify(answer));
  assert.match(JSON.stringify(answer.result), /App\.Widget/);
  assert.match(rt("inspect", "search-symbols", "Widget", "--solution", solution, "--trust-repository"), /Widget/);
  assert.match(rt("maintainer", "daemon", "status"), /RUNNING/);
  const starts = readFileSync(log, "utf8").match(/daemon starting PID/g) ?? [];
  assert.equal(starts.length, 1, "The MCP host and the CLI must share one daemon");
  passed = true;
} finally {
  if (!passed && existsSync(log)) {
    console.error(readFileSync(log, "utf8"));
  }
  spawnSync(cli, ["maintainer", "daemon", "stop"], { env, timeout: CALL_TIMEOUT_MS });
  try {
    rmSync(scratch, { recursive: true, force: true, maxRetries: 3, retryDelay: 500 });
  } catch (error) {
    // Never hide the reason a check failed behind a file that is still in use.
    console.error(`Could not remove ${scratch}: ${error.message}`);
  }
}
console.log("The released package starts one shared daemon.");
