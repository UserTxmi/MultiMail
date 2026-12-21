"""Disposable fixtures compatible with Accounts, LocalMail and MailCache v1."""
from contextlib import closing
import hashlib
import json
from pathlib import Path
import sqlite3
import uuid

COUNTS = (0, 1, 10, 50, 100)
CLIENT = "synthetic-bundle-mail.apps.googleusercontent.com"
HOST = "gmail.googleapis.com"
APP_ID = 0x424D4301

SCHEMA = """
CREATE TABLE usage(singleton INTEGER PRIMARY KEY CHECK(singleton=1), bytes INTEGER NOT NULL CHECK(bytes>=0));
INSERT INTO usage VALUES(1,0);
CREATE TABLE headers(id INTEGER PRIMARY KEY, account TEXT NOT NULL, folder TEXT NOT NULL COLLATE BINARY,
 validity INTEGER NOT NULL, uid INTEGER NOT NULL, utc INTEGER NOT NULL, zone INTEGER NOT NULL,
 sender TEXT NOT NULL, subject TEXT NOT NULL, unread INTEGER NOT NULL, charge INTEGER NOT NULL,
 UNIQUE(account,folder,validity,uid));
CREATE INDEX timeline ON headers(folder,utc DESC,account,validity DESC,uid DESC);
CREATE INDEX oldest ON headers(utc,id);
CREATE TABLE bodies(header INTEGER PRIMARY KEY REFERENCES headers(id) ON DELETE CASCADE,
 text TEXT NOT NULL, touched INTEGER NOT NULL, charge INTEGER NOT NULL);
CREATE INDEX lru ON bodies(touched,header);
"""


def cache_id(account):
    # .NET new Guid(ReadOnlySpan<byte>) uses little-endian fields 0..7.
    key = "\t".join(str(account[k]) for k in ("Id", "Host", "Port", "User", "ClientId"))
    return str(uuid.UUID(bytes_le=hashlib.sha256(key.encode()).digest()[:16]))


def seed(profile: Path, count: int, audit=False):
    """Only initialize a fresh profile; never open an existing user database."""
    if count not in COUNTS:
        raise ValueError("unsupported account count")
    profile.mkdir(mode=0o700, parents=True, exist_ok=False)
    accounts = [{"Id": str(uuid.UUID(int=i)), "User": f"demo{i:03}@example.invalid",
                 "Host": HOST, "Port": 0, "Removing": False, "ClientId": CLIENT}
                for i in range(1, count + 1)]
    for name, value in (("accounts.json", accounts), ("preferences.json", {"View": 0})):
        path = profile / name
        path.touch(mode=0o600, exist_ok=False)
        path.write_text(json.dumps(value), encoding="utf-8")
    db = profile / "mail.sqlite"
    db.touch(mode=0o600, exist_ok=False)
    with closing(sqlite3.connect(db)) as con, con:
        con.executescript(f"PRAGMA foreign_keys=ON; PRAGMA auto_vacuum=FULL;"
                          f"PRAGMA application_id={APP_ID}; PRAGMA user_version=1;" + SCHEMA)
        for table in ("headers", "bodies"):
            con.executescript(f"""
                CREATE TRIGGER {table}_insert AFTER INSERT ON {table} BEGIN
                 UPDATE usage SET bytes=bytes+NEW.charge WHERE singleton=1; END;
                CREATE TRIGGER {table}_size AFTER UPDATE OF charge ON {table} BEGIN
                 UPDATE usage SET bytes=bytes-OLD.charge+NEW.charge WHERE singleton=1; END;
                CREATE TRIGGER {table}_delete AFTER DELETE ON {table} BEGIN
                 UPDATE usage SET bytes=bytes-OLD.charge WHERE singleton=1; END;""")
        for i, account in enumerate(accounts):
            key = cache_id(account)
            for j in range(50):
                row = i * 50 + j + 1
                uid = f"{row:016x}".encode("ascii")  # Gmail opaque remote ID, NOT an IMAP integer UID
                sender, subject = "Sample <sample@example.invalid>", f"Sample {row:04d}"
                body = f"Offline synthetic message {row}."
                charge = 96 + sum(len(s.encode()) for s in ("INBOX", sender, subject)) + len(uid)
                con.execute("INSERT INTO headers VALUES(?,?,'INBOX',1,?,?,0,?,?,1,?)",
                            (row, key, uid, 638700000000000000 + row * 10000000, sender, subject, charge))
                con.execute("INSERT INTO bodies VALUES(?,?,?,?)", (row, body, row, 16 + len(body.encode())))
        # A final LRU alone cannot distinguish A,A,A,B from A,B,A,B.
        # One fixed-size observer row, no timestamp/event log. Adds a DB update per
        # real touched update in this instrumented workload, not to application code.
        if not audit:
            return db  # leave the measured profile's native schema and write load intact
        n = 50 * count
        con.executescript(f"""
            CREATE TABLE perf_reads(singleton INTEGER PRIMARY KEY CHECK(singleton=1),
             hits INTEGER NOT NULL, mismatch INTEGER NOT NULL);
            INSERT INTO perf_reads VALUES(1,0,0);
            CREATE TRIGGER perf_lru AFTER UPDATE OF touched ON bodies BEGIN
             UPDATE perf_reads SET
              mismatch=mismatch+CASE WHEN NEW.header = {n}-(hits%2)
                 AND NEW.touched = {n}+hits+1 THEN 0 ELSE 1 END,
              hits=hits+1 WHERE singleton=1; END;""")
    return db


def verify_reads(db: Path, count: int, attempted: int, audit=False):
    """After graceful exit each MailCache.GetBody hit sets touched=MAX(touched)+1."""
    n = count * 50
    with closing(sqlite3.connect(db.as_uri() + "?mode=ro", uri=True)) as con:
        headers = con.execute("SELECT COUNT(*) FROM headers").fetchone()[0]
        rows = dict(con.execute("SELECT header,touched FROM bodies"))
        observed = con.execute("SELECT hits,mismatch FROM perf_reads WHERE singleton=1").fetchone() if audit else None
    if headers != n or rows.keys() != set(range(1, n + 1)):
        raise ValueError("profile inventory changed")
    expected = {i: i for i in range(1, n + 1)}
    if count:
        if attempted < 4 or attempted % 2:
            raise ValueError("incomplete repeated reading cycle")
        expected[n], expected[n - 1] = n + attempted - 1, n + attempted
    elif attempted:
        raise ValueError("empty profile cannot be read")
    if rows != expected:
        raise ValueError("cached reads not verified: LRU differs from target bodies or exact count")
    if audit and observed != (attempted, 0):
        raise ValueError("cached reads not verified: per-touch sequence witness differs")
    return {"evidence": "post-exit full LRU" + (" and per-touch sequence witness" if audit else ""), "attempted": attempted,
            "verified_hits": attempted, "order_verified": bool(audit and count), "targets": [n, n - 1] if count else []}
