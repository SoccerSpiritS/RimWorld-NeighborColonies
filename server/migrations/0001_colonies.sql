-- One colony per author. The file itself is in "parts", so that listing colonies never reads files.
CREATE TABLE colonies (
  author TEXT PRIMARY KEY,
  id TEXT NOT NULL,
  -- Opens an unlisted colony. NULL for public ones.
  code TEXT UNIQUE,
  size INTEGER NOT NULL,
  hash TEXT NOT NULL,
  updated_at TEXT NOT NULL,
  -- Milliseconds since 1970.
  expires_at INTEGER NOT NULL
) WITHOUT ROWID;

CREATE UNIQUE INDEX public_ids ON colonies (id) WHERE code IS NULL;
CREATE INDEX newest_public ON colonies (updated_at DESC) WHERE code IS NULL;
CREATE INDEX expiry ON colonies (expires_at);

-- Base64, because D1 passes binary data to a Worker as a list of numbers, which is slow. A value may have up to 2 MB.
CREATE TABLE parts (
  author TEXT NOT NULL,
  n INTEGER NOT NULL,
  data TEXT NOT NULL,
  PRIMARY KEY (author, n)
);
