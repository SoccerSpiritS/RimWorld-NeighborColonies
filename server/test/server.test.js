// Runs the real Worker in Cloudflare's local engine, with a throwaway store.
import { after, before, test } from "node:test";
import assert from "node:assert/strict";
import { spawn, spawnSync } from "node:child_process";
import { createHash, randomBytes } from "node:crypto";
import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { gzipSync } from "node:zlib";

const PORT = 8791;
const BASE = `http://127.0.0.1:${PORT}/v2`;
const root = fileURLToPath(new URL("..", import.meta.url));
const sha = (data) => createHash("sha256").update(data).digest("hex");
const newKey = () => randomBytes(32).toString("hex");
const authorOf = (key) => sha("author:" + key).slice(0, 32);
const codeOf = (key) => sha("code:" + key).slice(0, 32);
const store = mkdtempSync(join(tmpdir(), "nc-server-"));
const file = gzipSync(JSON.stringify({ hello: "colony" }));
let worker;

const call = (path, { owner, visibility, method = "GET", body, headers = {}, ...rest } = {}) =>
  fetch(BASE + path, {
    method,
    body,
    headers: { ...(owner && { "X-Owner-Key": owner }), ...(visibility && { "X-Visibility": visibility }), ...headers },
    ...rest,
  });
const put = (id, owner, visibility = "public", body = file, more = {}) =>
  call("/colonies/" + id, { method: "PUT", owner, visibility, body, ...more });
const del = (id, owner) => call("/colonies/" + id, { method: "DELETE", owner });
const listed = async () => (await (await call("/colonies")).json()).colonies;
const status = async (path) => (await call(path)).status;

before(async () => {
  // The test config has no write limit, which would stop the test that fills the server.
  const wrangler = [join(root, "node_modules/wrangler/bin/wrangler.js"), "--config", join(root, "test/wrangler.test.jsonc")];
  const env = { ...process.env, WRANGLER_SEND_METRICS: "false", CI: "1" };
  const tables = spawnSync(process.execPath, [...wrangler, "d1", "migrations", "apply", "DB", "--local", "--persist-to", store], { cwd: root, env, encoding: "utf8" });
  assert.equal(tables.status, 0, tables.stdout + tables.stderr);
  worker = spawn(process.execPath, [
    ...wrangler, "dev", "--ip", "127.0.0.1", "--port", String(PORT), "--persist-to", store, "--show-interactive-dev-session=false",
  ], { cwd: root, env, stdio: ["ignore", "pipe", "pipe"] });
  let output = "";
  worker.stdout.on("data", (d) => (output += d));
  worker.stderr.on("data", (d) => (output += d));
  for (let i = 0; i < 100; i++) {
    if (await fetch(BASE + "/colonies").then((r) => r.status === 200, () => false)) return;
    if (worker.exitCode !== null) break;
    await new Promise((r) => setTimeout(r, 200));
  }
  throw new Error("The local server did not start:\n" + output);
});

after(async () => {
  if (worker.exitCode === null) {
    const gone = new Promise((r) => worker.once("exit", r));
    worker.kill();
    await gone;
  }
  try {
    rmSync(store, { recursive: true, force: true, maxRetries: 10, retryDelay: 200 });
  } catch (error) {
    console.log("left behind: " + store + " (" + error.code + ")");
  }
});

test("stores, lists, returns and replaces a public colony", async () => {
  const owner = newKey();
  assert.equal((await put("alpha-1", owner)).status, 200);
  const entry = (await listed()).find((c) => c.id === "alpha-1");
  assert.deepEqual(Object.keys(entry).sort(), ["author", "hash", "id", "size", "updatedAt"], "the key hash must not be listed");
  assert.equal(entry.author, authorOf(owner));
  assert.equal(entry.hash, sha(file));
  assert.equal(entry.size, file.length);

  const response = await call("/colonies/alpha-1");
  assert.equal(response.headers.get("X-Colony-Hash"), sha(file));
  assert.equal(response.headers.get("X-Colony-Author"), authorOf(owner));
  assert.deepEqual(Buffer.from(await response.arrayBuffer()), file);
  const known = { headers: { "X-Known-Hash": sha(file) } };
  assert.equal((await call("/colonies/alpha-1", known)).status, 204);

  const newer = gzipSync("newer");
  assert.equal((await put("alpha-1", owner, "public", newer)).status, 200);
  assert.deepEqual(Buffer.from(await (await call("/colonies/alpha-1", known)).arrayBuffer()), newer);
  assert.equal((await listed()).filter((c) => c.id === "alpha-1").length, 1);
});

test("an unlisted colony is only reachable with its code", async () => {
  const owner = newKey(), code = codeOf(owner);
  assert.equal((await put("hidden-1", owner, "unlisted")).status, 200);
  assert.ok(!(await listed()).some((c) => c.id === "hidden-1"));
  assert.equal(await status("/colonies/hidden-1"), 404);
  assert.equal(await status("/shared/" + codeOf(newKey())), 404);
  const response = await call("/shared/" + code);
  assert.equal(response.status, 200);
  assert.equal(response.headers.get("X-Colony-Author"), authorOf(owner));
  assert.deepEqual(Buffer.from(await response.arrayBuffer()), file);
});

test("changing the visibility leaves nothing behind", async () => {
  const owner = newKey(), code = codeOf(owner);
  await put("switch-1", owner, "public");
  await put("switch-1", owner, "unlisted");
  assert.equal(await status("/colonies/switch-1"), 404);
  assert.equal(await status("/shared/" + code), 200);
  await put("switch-1", owner, "public");
  assert.equal(await status("/colonies/switch-1"), 200);
  assert.equal(await status("/shared/" + code), 404);
  await put("switch-1", owner, "unlisted");
  assert.equal((await del("switch-1", owner)).status, 204);
  assert.equal(await status("/shared/" + code), 404);
  assert.equal(await status("/colonies/switch-1"), 404);
});

test("the code of a person stays the same when their colony moves", async () => {
  const owner = newKey(), code = codeOf(owner), moved = gzipSync("the new place");
  await put("ship-1", owner, "unlisted");
  await put("ship-2", owner, "unlisted", moved);
  assert.deepEqual(Buffer.from(await (await call("/shared/" + code)).arrayBuffer()), moved);
  // The mod takes down the old one afterwards.
  assert.equal((await del("ship-1", owner)).status, 204);
  assert.equal(await status("/shared/" + code), 200);
});

test("only the owner can replace or delete", async () => {
  const owner = newKey(), other = newKey();
  await put("owned-1", owner);
  for (const visibility of ["public", "unlisted"]) assert.equal((await put("owned-1", other, visibility)).status, 403);
  assert.equal((await del("owned-1", other)).status, 403);
  assert.equal((await del("owned-1")).status, 400);
  assert.equal(await status("/colonies/owned-1"), 200);
  assert.equal((await del("owned-1", owner)).status, 204);
  assert.equal(await status("/colonies/owned-1"), 404);
  assert.equal((await del("owned-1", owner)).status, 204);

  await put("owned-2", owner, "unlisted");
  assert.equal((await del("owned-2", other)).status, 204, "does not reveal that it exists");
  assert.equal(await status("/shared/" + codeOf(owner)), 200, "and does not delete it");
});

test("rejects bad ids, keys, methods, visibilities and files", async () => {
  const owner = newKey();
  for (const id of ["UPPER", "a%2Fb", "a.b", "a/b", "x".repeat(101), ""]) assert.equal((await put(id, owner)).status, 404, id);
  assert.equal((await put("bad-1", "short")).status, 400);
  assert.equal((await put("bad-1", owner, "everyone")).status, 400);
  assert.equal((await put("bad-1", owner, null)).status, 400);
  assert.equal((await put("bad-1", owner, "public", "this is not a gzip file at all")).status, 400);
  assert.equal((await call("/colonies", { method: "DELETE", owner })).status, 405);
  assert.equal((await call("/colonies/bad-1", { method: "POST", owner, body: file })).status, 405);
  assert.equal((await call("/shared/" + "a".repeat(32), { method: "PUT", owner, body: file })).status, 405);
  for (const path of ["/colonies/bad-1", "/shared/abc", "/shared", "/other", ""]) assert.equal(await status(path), 404, path);
});

test("enforces the size limit, also without a length header", async () => {
  const owner = newKey();
  const limit = 4 * 1024 * 1024;
  const big = (size) => { const b = Buffer.alloc(size); b[0] = 0x1f; b[1] = 0x8b; return b; };
  // Large files are stored in several parts.
  const large = Buffer.concat([big(10), randomBytes(limit - 10)]);
  assert.equal((await put("size-1", owner, "public", large)).status, 200);
  assert.ok(Buffer.from(await (await call("/colonies/size-1")).arrayBuffer()).equals(large), "comes back unchanged");
  assert.equal((await put("size-1", owner)).status, 200);
  assert.deepEqual(Buffer.from(await (await call("/colonies/size-1")).arrayBuffer()), file, "a small one leaves no parts of the large one");
  assert.equal((await put("size-2", owner, "public", big(limit + 1))).status, 413);
  const stream = new ReadableStream({
    start(c) { for (let i = 0; i < 5; i++) c.enqueue(new Uint8Array(big(1024 * 1024))); c.close(); },
  });
  // The local proxy turns the 413 into a 500 when the Worker stops reading early. unit.test.js checks the 413 itself.
  assert.ok([413, 500].includes((await put("size-3", owner, "public", stream, { duplex: "half" })).status));
  assert.equal(await status("/colonies/size-3"), 404);
});

test("everyone has one colony, and a new one takes the place of the old one", async () => {
  const mine = newKey(), other = newKey();
  await put("other-1", other);
  const reachable = async () => {
    const found = [];
    for (const id of ["one-a", "one-b", "one-c"]) {
      if ((await status("/colonies/" + id)) === 200) found.push("public " + id);
    }
    // The code belongs to the person, so it says nothing about which colony it opens.
    if ((await status("/shared/" + codeOf(mine))) === 200) found.push("unlisted");
    return found;
  };
  for (const [id, visibility] of [["one-a", "public"], ["one-b", "public"], ["one-a", "unlisted"], ["one-c", "unlisted"], ["one-c", "unlisted"], ["one-b", "public"]]) {
    assert.equal((await put(id, mine, visibility)).status, 200);
    assert.deepEqual(await reachable(), [visibility === "public" ? "public " + id : "unlisted"]);
  }
  assert.equal((await listed()).filter((c) => c.author === authorOf(mine)).length, 1);
  assert.equal(await status("/colonies/other-1"), 200, "others keep theirs");
  await del("one-b", mine);
  assert.deepEqual(await reachable(), []);
  assert.equal((await put("one-c", mine)).status, 200);
});

test("the server stores 500 colonies and lists the newest 100", async () => {
  const mine = newKey();
  assert.equal((await put("mine-1", mine)).status, 200);

  let full = false;
  for (let count = 0; !full; count += 10) {
    assert.ok(count < 520, "the server never reported to be full");
    const results = await Promise.all(Array.from({ length: 10 }, (_, i) => put(`many-${count + i}`, newKey())));
    full = results.some((r) => r.status === 409);
  }
  assert.equal((await put("one-more", newKey())).status, 409);
  assert.equal((await put("mine-2", mine, "public", gzipSync("newest"))).status, 200, "replacing works even if the server is full");
  const all = await listed();
  assert.equal(all.length, 100);
  assert.equal(all[0].id, "mine-2");
});
