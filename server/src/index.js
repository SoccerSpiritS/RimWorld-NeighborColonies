// Stores the latest snapshot of each colony for everyone who uses the mod. See docs/server-design.md.
//
// Keys:  p/<colony id>  public, listed
//        u/<code>       unlisted, only reachable with its code
//        a/<author>     key of the one colony this author has

const MAX_BYTES = 4 * 1024 * 1024;
const MAX_LISTED = 100;
const MAX_STORED = 500;
const KEEP_SECONDS = 60 * 24 * 60 * 60;
const REFRESH_POINTER = 30 * 24 * 60 * 60 * 1000;
const ID = /^[a-z0-9-]{1,100}$/;
const CODE = /^[0-9a-f]{32}$/;
const OWNER_KEY = /^[0-9a-f]{64}$/;

export default {
  async fetch(request, env) {
    try {
      return await handle(request, env);
    } catch (error) {
      // KV allows one write per second for each key.
      if (/429/.test(error?.message)) return problem(429, "Too many requests");
      console.error(error);
      return problem(500, "Server error");
    }
  },
};

async function handle(request, env) {
  const [, version, kind, name, ...rest] = new URL(request.url).pathname.split("/");
  if (version !== "v2" || rest.length) return problem(404, "Not found");

  if (kind === "shared" && CODE.test(name)) {
    return request.method === "GET" ? download(request, env, "u/" + name) : problem(405, "Method not allowed");
  }
  if (kind !== "colonies") return problem(404, "Not found");
  if (name === undefined) return request.method === "GET" ? list(env) : problem(405, "Method not allowed");
  if (!ID.test(name)) return problem(404, "Not found");
  if (request.method === "GET") return download(request, env, "p/" + name);
  if (request.method !== "PUT" && request.method !== "DELETE") return problem(405, "Method not allowed");

  const address = request.headers.get("CF-Connecting-IP") ?? "unknown";
  if (env.WRITES && !(await env.WRITES.limit({ key: address })).success) return problem(429, "Too many requests");
  const owner = await ownerOf(request, name);
  if (!owner) return problem(400, "Missing or malformed owner key");
  const banned = (env.BANNED ?? "").split(",").map((entry) => entry.trim());
  if (request.method === "PUT" && banned.includes(owner.author)) return problem(403, "Not allowed");

  const publicKey = "p/" + name, unlistedKey = "u/" + owner.code;
  const current = await stored(env, publicKey);
  if (current.exists && current.metadata?.owner !== owner.hash) return problem(403, "This colony belongs to someone else");
  if (request.method === "PUT") return upload(request, env, owner, publicKey, unlistedKey);

  // KV can report a colony as missing for a minute after its upload. Skipping the delete then would leave it online.
  await Promise.all([env.COLONIES.delete(publicKey), env.COLONIES.delete(unlistedKey)]);
  return new Response(null, { status: 204 });
}

/**
 * Everything the server knows about an uploader comes from the random key of their installation:
 * a hash to recognise the key, a public id that others can block, and the code of the unlisted colony.
 */
async function ownerOf(request, id) {
  const key = request.headers.get("X-Owner-Key") ?? "";
  if (!OWNER_KEY.test(key)) return null;
  return {
    hash: await sha256(key),
    author: (await sha256("author:" + key)).slice(0, 32),
    code: (await sha256("code:" + key + ":" + id)).slice(0, 32),
  };
}

async function list(env) {
  const colonies = (await entries(env, "p/")).map(({ name, metadata }) => ({
    id: name.slice(2),
    author: metadata.author,
    size: metadata.size,
    hash: metadata.hash,
    updatedAt: metadata.updatedAt,
  }));
  colonies.sort((a, b) => (a.updatedAt < b.updatedAt ? 1 : -1));
  // One colony per person, even if an older one has not been cleaned up yet.
  const seen = new Set();
  const newest = colonies.filter(({ author }) => !seen.has(author) && seen.add(author));
  return Response.json({ colonies: newest.slice(0, MAX_LISTED) }, { headers: { "Cache-Control": "no-store" } });
}

async function entries(env, prefix) {
  const found = [];
  let cursor;
  do {
    const page = await env.COLONIES.list({ prefix, cursor });
    found.push(...page.keys.filter((entry) => entry.metadata));
    cursor = page.list_complete ? undefined : page.cursor;
  } while (cursor);
  return found;
}

/** Answers 204 if the caller already has this version. */
async function download(request, env, key) {
  const { value, metadata } = await env.COLONIES.getWithMetadata(key, "stream");
  if (!value) return problem(404, "Not found");
  const headers = {
    "Content-Type": "application/octet-stream",
    "Cache-Control": "no-store",
    "X-Content-Type-Options": "nosniff",
    "X-Colony-Hash": metadata.hash,
    "X-Colony-Author": metadata.author,
  };
  if (request.headers.get("X-Known-Hash") === metadata.hash) {
    await value.cancel();
    return new Response(null, { status: 204, headers });
  }
  return new Response(value, { headers });
}

async function upload(request, env, owner, publicKey, unlistedKey) {
  const visibility = request.headers.get("X-Visibility");
  if (visibility !== "public" && visibility !== "unlisted") return problem(400, "Missing or unknown visibility");
  const [target, other] = visibility === "public" ? [publicKey, unlistedKey] : [unlistedKey, publicKey];

  const body = await readBody(request);
  if (!body) return problem(413, "Colony is too large");
  if (body.length < 20 || body[0] !== 0x1f || body[1] !== 0x8b) return problem(400, "Not a colony file");
  // A new colony takes the place of the one this author had before.
  const replaced = new Set([other]);
  if (!(await stored(env, target)).exists) {
    const all = await entries(env, target.slice(0, 2));
    const mine = all.filter((entry) => entry.metadata.author === owner.author);
    if (!mine.length && all.length >= MAX_STORED) return problem(409, "The server is full");
    for (const entry of mine) replaced.add(entry.name);
  }
  const pointer = "a/" + owner.author;
  const { value: previous, metadata: pointed } = await env.COLONIES.getWithMetadata(pointer, "text");
  if (previous) replaced.add(previous);
  replaced.delete(target);

  // First, so that a colony that is no longer public cannot stay listed if something fails after this.
  await Promise.all([...replaced].map((key) => env.COLONIES.delete(key)));
  if (previous !== target || !(Date.now() - pointed?.at < REFRESH_POINTER)) {
    await env.COLONIES.put(pointer, target, { metadata: { at: Date.now() }, expirationTtl: KEEP_SECONDS });
  }
  const saved = { owner: owner.hash, author: owner.author, size: body.length, hash: await sha256(body), updatedAt: new Date().toISOString() };
  await env.COLONIES.put(target, body, { metadata: saved, expirationTtl: KEEP_SECONDS });
  return Response.json({ hash: saved.hash, updatedAt: saved.updatedAt });
}

async function stored(env, key) {
  const { value, metadata } = await env.COLONIES.getWithMetadata(key, "stream");
  if (!value) return { exists: false };
  await value.cancel();
  return { exists: true, metadata };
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
  const digest = new Uint8Array(await crypto.subtle.digest("SHA-256", bytes));
  return Array.from(digest, (byte) => byte.toString(16).padStart(2, "0")).join("");
}

function problem(status, error) {
  return Response.json({ error }, { status, headers: { "Cache-Control": "no-store" } });
}
