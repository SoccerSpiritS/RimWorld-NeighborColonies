// Calls the Worker directly for cases that Cloudflare's local engine cannot show.
import { test } from "node:test";
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import worker from "../src/index.js";

const key = "a".repeat(64);
const sha = (text) => createHash("sha256").update(text).digest("hex");
const empty = async () => ({ value: null, metadata: null });
const request = (id, method, more = {}) => new Request("https://server/v2/colonies/" + id, {
  method, ...more, headers: { "X-Owner-Key": key, "X-Visibility": "public", ...more.headers },
});

test("deleting right after an upload works even if the store does not show the upload yet", async () => {
  // The local store has no delay, so a late answer of the real one is imitated here.
  const deleted = [];
  const env = { COLONIES: { getWithMetadata: empty, delete: async (name) => void deleted.push(name) } };
  assert.equal((await worker.fetch(request("fresh-1", "DELETE"), env)).status, 204);
  assert.deepEqual(deleted.sort(), ["p/fresh-1", "u/" + sha("code:" + key + ":fresh-1").slice(0, 32)]);
});

test("an upload without a length header is cut off at the limit", async () => {
  let sent = 0;
  const body = new ReadableStream({
    pull(c) { sent++; c.enqueue(new Uint8Array(1024 * 1024)); if (sent === 50) c.close(); },
  });
  const env = { COLONIES: { getWithMetadata: empty, put: async () => assert.fail("must not be stored") } };
  assert.equal((await worker.fetch(request("endless-1", "PUT", { body, duplex: "half" }), env)).status, 413);
  assert.ok(sent < 10, "stopped reading early, after " + sent + " MB");
});

test("the list shows one colony per author, even if an old one is still stored", async () => {
  const entry = (name, author, updatedAt) => ({ name, metadata: { author, updatedAt, owner: "x", size: 1, hash: "h" } });
  const keys = [entry("p/old", "one", "2026-01-01"), entry("p/new", "one", "2026-01-03"), entry("p/two", "two", "2026-01-02")];
  const env = { COLONIES: { list: async () => ({ keys, list_complete: true }) } };
  const { colonies } = await (await worker.fetch(new Request("https://server/v2/colonies"), env)).json();
  assert.deepEqual(colonies.map((c) => c.id), ["new", "two"]);
});

test("writes are limited, reads are not", async () => {
  const seen = [];
  const env = {
    COLONIES: { getWithMetadata: empty },
    WRITES: { limit: async ({ key }) => (seen.push(key), { success: false }) },
  };
  const from = { "CF-Connecting-IP": "192.0.2.1" };
  assert.equal((await worker.fetch(request("x-1", "PUT", { body: "x", headers: from }), env)).status, 429);
  assert.equal((await worker.fetch(request("x-1", "DELETE", { headers: from }), env)).status, 429);
  assert.equal((await worker.fetch(request("x-1", "GET", { headers: from }), env)).status, 404);
  assert.deepEqual(seen, ["192.0.2.1", "192.0.2.1"]);
});

test("a write that KV refuses as too fast is reported as such", async () => {
  const env = { COLONIES: { getWithMetadata: empty, delete: async () => { throw new Error("KV DELETE failed: 429 Too Many Requests"); } } };
  assert.equal((await worker.fetch(request("x-1", "DELETE"), env)).status, 429);
});

test("banned authors cannot upload, but can still take down", async () => {
  const env = { BANNED: "ffff, " + sha("author:" + key).slice(0, 32), COLONIES: { getWithMetadata: empty, delete: async () => {} } };
  assert.equal((await worker.fetch(request("x-1", "PUT", { body: "x" }), env)).status, 403);
  assert.equal((await worker.fetch(request("x-1", "DELETE"), env)).status, 204);
});
