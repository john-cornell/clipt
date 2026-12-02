import os
import sqlite3

SCHEMA = """
CREATE TABLE IF NOT EXISTS groups (
    id TEXT PRIMARY KEY,
    ciphertext BLOB NOT NULL,
    version INTEGER NOT NULL,
    updated_at TEXT NOT NULL,
    deleted INTEGER NOT NULL DEFAULT 0
);

CREATE TABLE IF NOT EXISTS kdf_params (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    salt BLOB NOT NULL,
    argon2_time_cost INTEGER NOT NULL,
    argon2_memory_cost_kib INTEGER NOT NULL,
    argon2_parallelism INTEGER NOT NULL,
    created_at TEXT NOT NULL
);

-- Every version ever written, so a group that got deleted or mangled can be put back.
-- A delete is recorded with the content it had at the time, so it can be restored too.
CREATE TABLE IF NOT EXISTS group_versions (
    group_id TEXT NOT NULL,
    version INTEGER NOT NULL,
    ciphertext BLOB NOT NULL,
    updated_at TEXT NOT NULL,
    deleted INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (group_id, version)
);

-- A known value encrypted with the sync key, so a client can tell a wrong passphrase
-- before it uploads anything encrypted with the wrong key.
CREATE TABLE IF NOT EXISTS key_check (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    ciphertext BLOB NOT NULL,
    created_at TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS sync_meta (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    next_version INTEGER NOT NULL
);
"""


def get_connection(db_path: str | None = None) -> sqlite3.Connection:
    resolved_path = db_path or os.environ.get("CLIPT_SYNC_DB_PATH") or "clipt_sync.db"
    conn = sqlite3.connect(resolved_path, timeout=5, isolation_level=None)
    conn.execute("PRAGMA journal_mode=WAL")
    return conn


def init_db(conn: sqlite3.Connection) -> None:
    conn.executescript(SCHEMA)
    row = conn.execute("SELECT next_version FROM sync_meta WHERE id = 1").fetchone()
    if row is None:
        conn.execute("INSERT INTO sync_meta (id, next_version) VALUES (1, 1)")

    # Databases from before group_versions existed: seed it with the current rows once
    if conn.execute("SELECT 1 FROM group_versions LIMIT 1").fetchone() is None:
        conn.execute(
            "INSERT OR IGNORE INTO group_versions (group_id, version, ciphertext, updated_at, deleted) "
            "SELECT id, version, ciphertext, updated_at, deleted FROM groups"
        )


def allocate_version(conn: sqlite3.Connection) -> int:
    """Must run inside a BEGIN IMMEDIATE transaction on conn; caller commits/rolls back."""
    row = conn.execute("SELECT next_version FROM sync_meta WHERE id = 1").fetchone()
    next_version = row[0]
    conn.execute("UPDATE sync_meta SET next_version = ? WHERE id = 1", (next_version + 1,))
    return next_version


MAX_VERSIONS_PER_GROUP = 50


def record_version(
    conn: sqlite3.Connection, group_id: str, version: int, ciphertext: bytes, updated_at: str, deleted: bool
) -> None:
    """Must run inside the same transaction as the write it records. Keeps the newest MAX_VERSIONS_PER_GROUP."""
    conn.execute(
        "INSERT INTO group_versions (group_id, version, ciphertext, updated_at, deleted) VALUES (?, ?, ?, ?, ?)",
        (group_id, version, ciphertext, updated_at, 1 if deleted else 0),
    )
    conn.execute(
        "DELETE FROM group_versions WHERE group_id = ? AND version NOT IN ("
        "SELECT version FROM group_versions WHERE group_id = ? ORDER BY version DESC LIMIT ?)",
        (group_id, group_id, MAX_VERSIONS_PER_GROUP),
    )
