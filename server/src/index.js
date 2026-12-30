// Stores the latest snapshot of each colony for everyone who uses the mod. See docs/server-design.md.
// The tables are described in migrations/.

import { Buffer } from "node:buffer";

const MAX_BYTES = 4 * 1024 * 1024;
const MAX_LISTED = 100;
/** Public and unlisted colonies each. */
const MAX_STORED = 500;
/** All files together. Base64 makes them a third larger, and a free database holds 500 MB. */
const MAX_STORED_BYTES = 330 * 1000 * 1000;
const KEEP_MS = 60 * 24 * 60 * 60 * 1000;
/** Bytes per part. Divisible by three, so that the parts can be joined as base64 text. */
const PART_BYTES = 1_425_000;
const ID = /^[a-z0-9-]{1,100}$/;
const CODE = /^[0-9a-f]{32}$/;
const OWNER_KEY = /^[0-9a-f]{64}$/;

export default {
  async fetch(request, env) {
    try {
      return await handle(request, env);
    } catch (error) {
      console.error(error);
      return problem(500, "Server error");
    }
  },

  /** Runs once a day. Expired colonies are not served any more even before that. */
  async scheduled(event, env) {
    const now = Date.now();
    await env.DB.batch([
      env.DB.prepare("DELETE FROM parts WHERE author IN (SELECT author FROM colonies WHERE expires_at <= ?)").bind(now),
      env.DB.prepare("DELETE FROM colonies WHERE expires_at <= ?").bind(now),
    ]);
  },
};

async function handle(request, env) {
  const [, version, kind, name, ...rest] = new URL(request.url).pathname.split("/");
  if (version !== "v2" || rest.length) return problem(404, "Not found");

  if (kind === "shared" && CODE.test(name)) {
    return request.method === "GET" ? download(request, env, "code = ?", name) : problem(405, "Method not allowed");
  }
  if (kind !== "colonies") return problem(404, "Not found");
  if (name === undefined) return request.method === "GET" ? list(env) : problem(405, "Method not allowed");
  if (!ID.test(name)) return problem(404, "Not found");
  if (request.method === "GET") return download(request, env, "id = ? AND code IS NULL", name);
  if (request.method !== "PUT" && request.method !== "DELETE") return problem(405, "Method not allowed");

  const address = request.headers.get("CF-Connecting-IP") ?? "unknown";
  if (env.WRITES && !(await env.WRITES.limit({ key: address })).success) return problem(429, "Too many requests");
  const owner = await ownerOf(request);
  if (!owner) return problem(400, "Missing or malformed owner key");
  const banned = (env.BANNED ?? "").split(",").map((entry) => entry.trim());
  if (request.method === "PUT" && banned.includes(owner.author)) return problem(403, "Not allowed");

  const holder = await env.DB.prepare("SELECT author FROM colonies WHERE id = ? AND code IS NULL").bind(name).first();
  if (holder && holder.author !== owner.author) return problem(403, "This colony belongs to someone else");
  if (request.method === "PUT") return upload(request, env, owner, name);

  // The author may have another colony by now, which has to stay.
  await env.DB.batch([
    env.DB.prepare("DELETE FROM parts WHERE author IN (SELECT author FROM colonies WHERE author = ? AND id = ?)").bind(owner.author, name),
    env.DB.prepare("DELETE FROM colonies WHERE author = ? AND id = ?").bind(owner.author, name),
  ]);
  return new Response(null, { status: 204 });
}

/**
 * Everything the server knows about an uploader comes from the random key of their installation:
 * a public id that others can block, and the code that opens their colony while it is unlisted. The key itself is not stored.
 */
async function ownerOf(request) {
  const key = request.headers.get("X-Owner-Key") ?? "";
  if (!OWNER_KEY.test(key)) return null;
  return {
    author: (await sha256("author:" + key)).slice(0, 32),
    code: (await sha256("code:" + key)).slice(0, 32),
  };
}

async function list(env) {
  const { results } = await env.DB.prepare(
    // Left to itself, SQLite would read all public colonies and sort them. The free plan counts every row that is read.
    "SELECT id, author, size, hash, updated_at AS updatedAt FROM colonies INDEXED BY newest_public " +
      "WHERE code IS NULL AND expires_at > ? ORDER BY updated_at DESC LIMIT ?",
  ).bind(Date.now(), MAX_LISTED).all();
  return Response.json({ colonies: results }, { headers: { "Cache-Control": "no-store" } });
}

/** Answers 204 if the caller already has this version. */
async function download(request, env, where, value) {
  const now = Date.now();
  const find = env.DB.prepare(`SELECT author, hash FROM colonies WHERE ${where} AND expires_at > ?`).bind(value, now);
  const known = request.headers.get("X-Known-Hash");
  if (known) {
    const colony = await find.first();
    if (!colony) return problem(404, "Not found");
    if (colony.hash === known) return new Response(null, { status: 204, headers: headersOf(colony) });
  }
  // Together, so that an upload in between cannot mix the parts of two versions.
  const [found, parts] = await env.DB.batch([
    find,
    env.DB.prepare(`SELECT data FROM parts WHERE author = (SELECT author FROM colonies WHERE ${where} AND expires_at > ?) ORDER BY n`).bind(value, now),
  ]);
  if (!found.results.length) return problem(404, "Not found");
  return new Response(Buffer.from(parts.results.map((part) => part.data).join(""), "base64"), { headers: headersOf(found.results[0]) });
}

function headersOf(colony) {
  return {
    "Content-Type": "application/octet-stream",
    "Cache-Control": "no-store",
    "X-Content-Type-Options": "nosniff",
    "X-Colony-Hash": colony.hash,
    "X-Colony-Author": colony.author,
  };
}

async function upload(request, env, owner, id) {
  const visibility = request.headers.get("X-Visibility");
  if (visibility !== "public" && visibility !== "unlisted") return problem(400, "Missing or unknown visibility");

  const body = await readBody(request);
  if (!body) return problem(413, "Colony is too large");
  if (body.length < 20 || body[0] !== 0x1f || body[1] !== 0x8b) return problem(400, "Not a colony file");

  // Whoever has a place already can always replace their colony.
  if (!(await env.DB.prepare("SELECT 1 FROM colonies WHERE author = ?").bind(owner.author).first())) {
    const used = await env.DB.prepare(
      "SELECT COUNT(*) FILTER (WHERE (code IS NULL) = ?) AS colonies, COALESCE(SUM(size), 0) AS bytes FROM colonies",
    ).bind(visibility === "public" ? 1 : 0).first();
    if (used.colonies >= MAX_STORED || used.bytes + body.length > MAX_STORED_BYTES) return problem(409, "The server is full");
  }

  const hash = await sha256(body), now = new Date(), updatedAt = now.toISOString();
  const statements = [
    env.DB.prepare("DELETE FROM parts WHERE author = ?").bind(owner.author),
    // One row per author, so a new colony takes the place of the one before.
    env.DB.prepare(
      "INSERT INTO colonies (author, id, code, size, hash, updated_at, expires_at) VALUES (?, ?, ?, ?, ?, ?, ?) " +
      // Not INSERT OR REPLACE: that would also remove someone else's colony with the same id.
      "ON CONFLICT (author) DO UPDATE SET id = excluded.id, code = excluded.code, size = excluded.size, hash = excluded.hash, " +
      "updated_at = excluded.updated_at, expires_at = excluded.expires_at",
    ).bind(owner.author, id, visibility === "public" ? null : owner.code, body.length, hash, updatedAt, now.getTime() + KEEP_MS),
  ];
  for (let start = 0, n = 0; start < body.length; start += PART_BYTES, n++) {
    const data = Buffer.from(body.buffer, start, Math.min(PART_BYTES, body.length - start)).toString("base64");
    statements.push(env.DB.prepare("INSERT INTO parts (author, n, data) VALUES (?, ?, ?)").bind(owner.author, n, data));
  }
  // A batch either happens completely or not at all.
  await env.DB.batch(statements);
  return Response.json({ hash, updatedAt });
}

/** Returns null as soon as the limit is passed, whatever Content-Length claims. */
async function readBody(request) {
  if (Number(request.headers.get("Content-Length") ?? 0) > MAX_BYTES) return null;
  const chunks = [];
  let size = 0;
  for await (const chunk of request.body ?? []) {
    size += chunk.length;
    if (size > MAX_BYTES) return null;
    chunks.push(chunk);
  }
  const body = new Uint8Array(size);
  let offset = 0;
  for (const chunk of chunks) {
    body.set(chunk, offset);
    offset += chunk.length;
  }
  return body;
}

async function sha256(data) {
  const bytes = typeof data === "string" ? new TextEncoder().encode(data) : data;
  return Buffer.from(await crypto.subtle.digest("SHA-256", bytes)).toString("hex");
}

function problem(status, error) {
  return Response.json({ error }, { status, headers: { "Cache-Control": "no-store" } });
}
