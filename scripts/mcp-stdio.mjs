#!/usr/bin/env node
// Lets an MCP client that only starts local (stdio) servers, such as Claude Desktop, use the add-in's
// HTTP endpoint. Each JSON-RPC line on stdin is POSTed to http://localhost:48884/mcp and the answer is
// written to stdout as one line. No dependencies; Node 18 or later.
//
// Claude Desktop may start before Revit. Then `initialize` is answered here, every other request gets an
// error saying Revit is not reachable, and once the add-in answers /health a tools/list_changed
// notification tells the client to fetch Revit's tools.
import readline from 'node:readline';

const BASE = process.env.DF_REVIT_URL ?? 'http://localhost:48884';
const TIMEOUT_MS = 5 * 60 * 1000;
const POLL_MS = 5000;

let polling = null;
let closed = false;

const write = (msg) => process.stdout.write(JSON.stringify(msg) + '\n');
const log = (text) => process.stderr.write(`[df-revit] ${text}\n`);

async function post(msg) {
  const res = await fetch(`${BASE}/mcp`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', Accept: 'application/json, text/event-stream' },
    body: JSON.stringify(msg),
    signal: AbortSignal.timeout(TIMEOUT_MS),
  });
  const text = await res.text();
  return text.trim() ? JSON.parse(text) : null;
}

function offlineAnswer(msg, error) {
  if (msg.method === 'initialize') {
    return {
      jsonrpc: '2.0', id: msg.id,
      result: {
        protocolVersion: msg.params?.protocolVersion ?? '2025-06-18',
        capabilities: { tools: { listChanged: true } },
        serverInfo: { name: 'df-revit-bridge (waiting for Revit)', version: '0' },
      },
    };
  }
  if (msg.method === 'tools/list') return { jsonrpc: '2.0', id: msg.id, result: { tools: [] } };
  if (msg.method === 'ping') return { jsonrpc: '2.0', id: msg.id, result: {} };
  return {
    jsonrpc: '2.0', id: msg.id,
    error: { code: -32000, message: `Revit is not reachable at ${BASE} (${error}). Open Revit with the DF Revit Bridge add-in loaded, then try again.` },
  };
}

function waitForRevit() {
  if (polling || closed) return;
  polling = setInterval(async () => {
    try {
      const res = await fetch(`${BASE}/health`, { signal: AbortSignal.timeout(2000) });
      if (!res.ok) return;
      clearInterval(polling);
      polling = null;
      log('Revit is reachable; asking the client to reload the tools.');
      write({ jsonrpc: '2.0', method: 'notifications/tools/list_changed' });
    } catch { /* still not there */ }
  }, POLL_MS);
}

async function handle(line) {
  let msg;
  try { msg = JSON.parse(line); } catch { return; }
  const isRequest = msg.method !== undefined && msg.id !== undefined;
  try {
    const answer = await post(msg);
    if (isRequest && answer) write(answer);
  } catch (e) {
    const reason = e?.cause?.code ?? e?.name ?? String(e);
    log(`${msg.method ?? 'message'}: ${reason}`);
    if (isRequest) {
      write(offlineAnswer(msg, reason));
      waitForRevit();
    }
  }
}

const pending = new Set();
readline.createInterface({ input: process.stdin })
  .on('line', (line) => {
    if (!line.trim()) return;
    const job = handle(line).finally(() => pending.delete(job));
    pending.add(job);
  })
  // The client closed stdin: finish what is in flight and stop polling, so Node exits by itself
  // (process.exit while fetch sockets close trips a libuv assertion on Windows).
  .on('close', async () => {
    closed = true;
    await Promise.allSettled([...pending]);
    clearInterval(polling);
  });
