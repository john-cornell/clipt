import base64

from app import db as db_module


def _b64(data: bytes) -> str:
    return base64.b64encode(data).decode("ascii")


def _put(client, group_id: str, content: bytes, based_on: int) -> int:
    response = client.put(f"/groups/{group_id}", json={"ciphertext": _b64(content), "based_on_version": based_on})
    assert response.status_code == 200
    return response.json()["version"]


def test_every_write_is_kept_and_listed_newest_first(client):
    v1 = _put(client, "g1", b"first", 0)
    v2 = _put(client, "g1", b"second", v1)

    versions = client.get("/history").json()["versions"]

    assert [(v["group_id"], v["version"], v["deleted"]) for v in versions] == [("g1", v2, False), ("g1", v1, False)]
    assert versions[1]["size"] == len(b"first")


def test_old_version_content_can_be_fetched(client):
    v1 = _put(client, "g1", b"first", 0)
    _put(client, "g1", b"second", v1)

    response = client.get(f"/history/g1/{v1}")

    assert response.status_code == 200
    assert base64.b64decode(response.json()["ciphertext"]) == b"first"


def test_delete_is_recorded_with_the_content_it_had(client):
    v1 = _put(client, "g1", b"keep me", 0)
    deleted_version = client.request("DELETE", "/groups/g1", json={"based_on_version": v1}).json()["version"]

    versions = client.get("/history").json()["versions"]
    assert versions[0]["version"] == deleted_version
    assert versions[0]["deleted"] is True
    content = client.get(f"/history/g1/{deleted_version}").json()["ciphertext"]
    assert base64.b64decode(content) == b"keep me"


def test_deleted_group_can_be_restored_by_pushing_old_content(client):
    v1 = _put(client, "g1", b"keep me", 0)
    deleted_version = client.request("DELETE", "/groups/g1", json={"based_on_version": v1}).json()["version"]

    restored = _put(client, "g1", b"keep me", deleted_version)

    pulled = client.get(f"/groups?since={deleted_version}").json()["groups"]
    assert pulled[0]["version"] == restored
    assert pulled[0]["deleted"] is False


def test_missing_version_is_404(client):
    assert client.get("/history/nope/1").status_code == 404


def test_history_is_capped_per_group(client, monkeypatch):
    monkeypatch.setattr(db_module, "MAX_VERSIONS_PER_GROUP", 3)
    version = 0
    for i in range(5):
        version = _put(client, "g1", f"v{i}".encode(), version)

    versions = client.get("/history").json()["versions"]

    assert len(versions) == 3
    assert versions[0]["version"] == version


def test_existing_rows_are_seeded_into_history(db_path):
    conn = db_module.get_connection(db_path)
    conn.executescript(
        "CREATE TABLE groups (id TEXT PRIMARY KEY, ciphertext BLOB NOT NULL, version INTEGER NOT NULL, "
        "updated_at TEXT NOT NULL, deleted INTEGER NOT NULL DEFAULT 0);"
    )
    conn.execute("INSERT INTO groups VALUES ('old', x'01', 7, '2026-01-01', 0)")

    db_module.init_db(conn)

    row = conn.execute("SELECT group_id, version FROM group_versions").fetchone()
    assert row == ("old", 7)


def test_key_check_is_empty_then_write_once(client):
    assert client.get("/key-check").json() == {"ciphertext": None}

    assert client.put("/key-check", json={"ciphertext": _b64(b"check")}).status_code == 200
    assert client.put("/key-check", json={"ciphertext": _b64(b"other")}).status_code == 409

    assert base64.b64decode(client.get("/key-check").json()["ciphertext"]) == b"check"


def test_new_endpoints_need_auth(unauthed_client):
    assert unauthed_client.get("/history").status_code == 401
    assert unauthed_client.get("/history/g1/1").status_code == 401
    assert unauthed_client.get("/key-check").status_code == 401
    assert unauthed_client.put("/key-check", json={"ciphertext": "eA=="}).status_code == 401
