// Calls the Worker directly, with SQLite in place of D1, for cases that need a clock or a prepared store.
import { beforeEach, test } from "node:test";
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";
import { DatabaseSync } from "node:sqlite";
import { gzipSync } from "node:zlib";
import worker from "../src/index.js";

const DAY = 24 * 60 * 60 * 1000;
const keyOf = (letter) => letter.repeat(64);
const sha = (text) => createHash("sha256").update(text).digest("hex");
const authorOf = (key) => sha("author:" + key).slice(0, 32);
const codeOf = (key, id) => sha("code:" + key + ":" + id).slice(0, 32);
const file = gzipSync(JSON.stringify({ hello: "colony" }));
let db, env;

beforeEach(() => {
  db = new DatabaseSync(":memory:");
  db.exec(readFileSync(new URL("../migrations/0001_colonies.sql", import.meta.url), "utf8"));
  const prepare = (sql, values = []) => ({
    bind: (...bound) => prepare(sql, bound),
    first: async () => db.prepare(sql).get(...values) ?? null,
    all: async () => ({ results: db.prepare(sql).all(...values) }),
  });
  const batch = async (statements) => {
    db.exec("BEGIN");
    try {
      const results = [];
      for (const statement of statements) results.push(await statement.all());
      db.exec("COMMIT");
      return results;
    } catch (error) {
      db.exec("ROLLBACK");
      throw error;
    }
  };
  env = { DB: { prepare, batch } };
});

const call = (path, { method = "GET", key = keyOf("a"), body, headers, visibility = "public" } = {}) =>
  worker.fetch(new Request("https://server/v2/" + path, {
    method, body, ...(body instanceof ReadableStream && { duplex: "half" }), headers: { "X-Owner-Key": key, "X-Visibility": visibility, ...headers },
  }), env);
const put = (id, options = {}) => call("colonies/" + id, { method: "PUT", body: file, ...options });
const count = (table) => db.prepare("SELECT COUNT(*) AS n FROM " + table).get().n;
const listed = async () => (await (await call("colonies")).json()).colonies.map((c) => c.id);

test("an expired colony is not served, and is deleted with its file by the daily cleanup", async (t) => {
  t.mock.timers.enable({ apis: ["Date"], now: Date.now() });
  await put("old-1");
  await put("old-2", { key: keyOf("b"), visibility: "unlisted" });
  t.mock.timers.tick(59 * DAY);
  await put("new-1", { key: keyOf("c") });
  assert.equal((await listed()).length, 2);
  t.mock.timers.tick(2 * DAY);
  assert.deepEqual(await listed(), ["new-1"]);
  assert.equal((await call("colonies/old-1")).status, 404);
  assert.equal((await call("colonies/old-1", { headers: { "X-Known-Hash": sha(file) } })).status, 404);
  assert.equal((await call("shared/" + codeOf(keyOf("b"), "old-2"))).status, 404);
  assert.equal(count("parts"), 3);
  await worker.scheduled({}, env);
  assert.deepEqual([count("colonies"), count("parts")], [1, 1]);
  assert.equal((await call("colonies/new-1")).status, 200);
});

test("nothing but the hash of the key is stored", async () => {
  await put("secret-1");
  await put("secret-2", { visibility: "unlisted" });
  assert.ok(!JSON.stringify([db.prepare("SELECT * FROM colonies").all(), db.prepare("SELECT * FROM parts").all()]).includes(keyOf("a")));
});

test("deleting an earlier colony keeps the one that took its place", async () => {
  await put("first-1");
  await put("second-1");
  assert.equal((await call("colonies/first-1", { method: "DELETE" })).status, 204);
  assert.equal((await call("colonies/second-1")).status, 200);
  assert.deepEqual([count("colonies"), count("parts")], [1, 1]);
});

test("two people uploading the same id at once cannot replace each other", async () => {
  // The other one becomes visible only after the check for the owner.
  await put("same-1", { key: keyOf("b") });
  const { prepare } = env.DB;
  env.DB.prepare = (sql) => (sql.startsWith("SELECT author FROM colonies WHERE id") ? { bind: () => ({ first: async () => null }) } : prepare(sql));
  const quiet = console.error;
  console.error = () => {};
  assert.equal((await put("same-1").finally(() => (console.error = quiet))).status, 500);
  assert.deepEqual(db.prepare("SELECT author FROM colonies").all().map((row) => row.author), [authorOf(keyOf("b"))]);
  assert.equal(count("parts"), 1, "nothing half-done stays behind");
});

test("refuses new people when the files would no longer fit, but not those who have a place", async () => {
  await put("mine-1");
  db.prepare("INSERT INTO colonies VALUES ('someone', 'huge-1', 'code', ?, 'hash', '2026-01-01', ?)").run(330 * 1000 * 1000 - 50, Date.now() + DAY);
  assert.equal((await put("other-1", { key: keyOf("b") })).status, 409);
  assert.equal((await put("mine-2")).status, 200);
});

test("an upload without a length header is cut off at the limit", async () => {
  let sent = 0;
  const body = new ReadableStream({
    pull(c) { sent++; c.enqueue(new Uint8Array(1024 * 1024)); if (sent === 50) c.close(); },
  });
  assert.equal((await put("endless-1", { body })).status, 413);
  assert.ok(sent < 10, "stopped reading early, after " + sent + " MB");
  assert.equal(count("colonies"), 0);
});

test("writes are limited, reads are not", async () => {
  const seen = [];
  env.WRITES = { limit: async ({ key }) => (seen.push(key), { success: false }) };
  const headers = { "CF-Connecting-IP": "192.0.2.1" };
  assert.equal((await put("x-1", { headers })).status, 429);
  assert.equal((await call("colonies/x-1", { method: "DELETE", headers })).status, 429);
  assert.equal((await call("colonies/x-1", { headers })).status, 404);
  assert.deepEqual(seen, ["192.0.2.1", "192.0.2.1"]);
});

test("banned authors cannot upload, but can still take down", async () => {
  await put("x-1");
  env.BANNED = "ffff, " + authorOf(keyOf("a"));
  assert.equal((await put("x-1")).status, 403);
  assert.equal((await call("colonies/x-1", { method: "DELETE" })).status, 204);
  assert.equal(count("colonies"), 0);
});

test("what players do most often reads only the rows it needs", async () => {
  await put("x-1");
  await put("x-2", { key: keyOf("b"), visibility: "unlisted" });
  const { prepare } = env.DB;
  let used = [];
  env.DB.prepare = (sql) => (used.push(sql), prepare(sql));
  const plansOf = async (path, headers) => {
    used = [];
    assert.ok((await call(path, { headers })).ok);
    return used.map((sql) => db.prepare("EXPLAIN QUERY PLAN " + sql).all(...Array(sql.split("?").length - 1).fill(0)).map((row) => row.detail).join("; "));
  };
  const known = { "X-Known-Hash": sha(file) };
  const [list] = await plansOf("colonies");
  assert.match(list, /USING INDEX newest_public/);
  for (const path of ["colonies/x-1", "shared/" + codeOf(keyOf("b"), "x-2")]) {
    assert.equal((await plansOf(path, known)).length, 1, "nothing is read of a file that the caller has");
    used = [list, ...(await plansOf(path)), ...(await plansOf(path, known))];
    for (const plan of used) assert.doesNotMatch(plan, /SCAN (colonies|parts)(?! USING INDEX newest_public)|TEMP B-TREE/);
  }
});
