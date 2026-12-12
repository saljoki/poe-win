CREATE TABLE alpha_format(version INTEGER PRIMARY KEY CHECK(version = 1)) STRICT;
INSERT INTO alpha_format VALUES(1);
CREATE TABLE alpha_rooms(
    id TEXT PRIMARY KEY NOT NULL, owner TEXT NOT NULL, data BLOB NOT NULL,
    holds INTEGER NOT NULL CHECK(holds IN (0,1))
) STRICT;
CREATE INDEX alpha_owner_rooms ON alpha_rooms(owner, id);
CREATE UNIQUE INDEX alpha_host_slot ON alpha_rooms(holds) WHERE holds = 1;

CREATE TABLE alpha_events(
    room TEXT NOT NULL REFERENCES alpha_rooms(id), seq INTEGER NOT NULL, data BLOB NOT NULL,
    PRIMARY KEY(room, seq)
) STRICT;
CREATE TRIGGER alpha_events_replace BEFORE INSERT ON alpha_events
WHEN EXISTS(SELECT 1 FROM alpha_events WHERE room=NEW.room AND seq=NEW.seq)
BEGIN SELECT RAISE(ABORT,'immutable alpha event'); END;
CREATE TRIGGER alpha_events_update BEFORE UPDATE ON alpha_events
BEGIN SELECT RAISE(ABORT,'immutable alpha event'); END;
CREATE TRIGGER alpha_events_delete BEFORE DELETE ON alpha_events
BEGIN SELECT RAISE(ABORT,'immutable alpha event'); END;

CREATE TABLE alpha_receipts(
    owner TEXT NOT NULL, scope TEXT NOT NULL, key TEXT NOT NULL, digest TEXT NOT NULL,
    room TEXT NOT NULL REFERENCES alpha_rooms(id), version INTEGER NOT NULL,
    PRIMARY KEY(owner, scope, key), FOREIGN KEY(room, version) REFERENCES alpha_events(room, seq)
) STRICT;

CREATE TABLE alpha_quarantine(kind INTEGER NOT NULL, id TEXT NOT NULL, PRIMARY KEY(kind, id)) STRICT;

-- A rolled-back reader still sees this guard. A legacy start cannot bypass an undrained alpha room.
CREATE TRIGGER alpha_guard_legacy_slot BEFORE UPDATE OF holds ON rooms
WHEN NEW.holds=1 AND EXISTS(SELECT 1 FROM alpha_rooms WHERE holds=1)
BEGIN SELECT RAISE(ABORT,'alpha host slot in use'); END;
