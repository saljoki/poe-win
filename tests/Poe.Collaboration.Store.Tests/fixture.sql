-- Synthetic data model for the transaction experiments. This is not an on-disk
-- format that production code or another track may consume.
CREATE TABLE rooms (
    id TEXT PRIMARY KEY NOT NULL,
    version INTEGER NOT NULL CHECK(version >= 1),
    state TEXT NOT NULL CHECK(state IN ('running','paused','draft','cancelled'))
) STRICT;
CREATE UNIQUE INDEX one_running ON rooms(state) WHERE state='running';
CREATE TABLE events (
    room TEXT NOT NULL REFERENCES rooms(id),
    seq INTEGER NOT NULL CHECK(seq >= 1),
    kind TEXT NOT NULL,
    payload TEXT NOT NULL,
    PRIMARY KEY(room,seq)
) STRICT;
CREATE TRIGGER immutable_update BEFORE UPDATE ON events BEGIN SELECT RAISE(ABORT,'immutable event'); END;
CREATE TRIGGER immutable_delete BEFORE DELETE ON events BEGIN SELECT RAISE(ABORT,'immutable event'); END;
CREATE TABLE receipts (
    room TEXT NOT NULL, actor TEXT NOT NULL, key TEXT NOT NULL, digest TEXT NOT NULL,
    version INTEGER NOT NULL, PRIMARY KEY(room,actor,key),
    FOREIGN KEY(room,version) REFERENCES events(room,seq)
) STRICT;
CREATE TABLE claims (
    room TEXT NOT NULL REFERENCES rooms(id), turn TEXT NOT NULL,
    disposition TEXT NOT NULL CHECK(disposition IN ('acquired','completed','unknown')),
    outcome TEXT, PRIMARY KEY(room,turn)
) STRICT;
CREATE TABLE decisions (
    room TEXT NOT NULL, request TEXT NOT NULL, digest TEXT NOT NULL, approval_seq INTEGER NOT NULL,
    PRIMARY KEY(room,request), FOREIGN KEY(room,approval_seq) REFERENCES events(room,seq)
) STRICT;
CREATE TRIGGER decisions_update BEFORE UPDATE ON decisions BEGIN SELECT RAISE(ABORT,'immutable decision'); END;
CREATE TRIGGER decisions_delete BEFORE DELETE ON decisions BEGIN SELECT RAISE(ABORT,'immutable decision'); END;
CREATE TABLE artifacts (
    room TEXT NOT NULL, seq INTEGER NOT NULL, sha256 TEXT NOT NULL
        CHECK(length(sha256)=64 AND sha256 NOT GLOB '*[^0-9a-f]*'),
    PRIMARY KEY(room,seq,sha256), FOREIGN KEY(room,seq) REFERENCES events(room,seq)
) STRICT;
CREATE TABLE consumed (
    room TEXT NOT NULL, request TEXT NOT NULL, PRIMARY KEY(room,request),
    FOREIGN KEY(room,request) REFERENCES decisions(room,request)
) STRICT;
PRAGMA user_version=1;
