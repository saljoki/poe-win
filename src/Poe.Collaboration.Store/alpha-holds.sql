-- #176: owner release of one account hold: a usage limit, a failed sign-in or an Unknown turn. Applied on every attach; every
-- statement is idempotent.
-- alpha_holds indexes each hold-creating settlement and is rebuilt from immutable room history at startup.
-- alpha_releases is the authoritative, append-only record of releases, each naming one settlement.
-- Neither replaces alpha_quarantine: a rolled-back reader still enforces every hold recorded there.
CREATE TABLE IF NOT EXISTS alpha_holds(
    room TEXT NOT NULL, seq INTEGER NOT NULL, seat TEXT NOT NULL, account TEXT NOT NULL,
    reason INTEGER NOT NULL CHECK(reason IN (2,3,4)), at INTEGER NOT NULL,
    PRIMARY KEY(room, seq), FOREIGN KEY(room, seq) REFERENCES alpha_events(room, seq)
) STRICT;
CREATE INDEX IF NOT EXISTS alpha_holds_account ON alpha_holds(account);
CREATE INDEX IF NOT EXISTS alpha_holds_seat ON alpha_holds(seat);
CREATE TRIGGER IF NOT EXISTS alpha_holds_update BEFORE UPDATE ON alpha_holds
BEGIN SELECT RAISE(ABORT,'immutable alpha hold'); END;
CREATE TRIGGER IF NOT EXISTS alpha_holds_delete BEFORE DELETE ON alpha_holds
BEGIN SELECT RAISE(ABORT,'immutable alpha hold'); END;

CREATE TABLE IF NOT EXISTS alpha_releases(
    seq INTEGER PRIMARY KEY, owner TEXT NOT NULL, key TEXT NOT NULL, digest TEXT NOT NULL,
    room TEXT NOT NULL, hold INTEGER NOT NULL, account TEXT NOT NULL, data BLOB NOT NULL,
    UNIQUE(owner, key), UNIQUE(room, hold), FOREIGN KEY(room, hold) REFERENCES alpha_events(room, seq)
) STRICT;
CREATE TRIGGER IF NOT EXISTS alpha_releases_replace BEFORE INSERT ON alpha_releases
WHEN EXISTS(SELECT 1 FROM alpha_releases WHERE seq=NEW.seq OR (owner=NEW.owner AND key=NEW.key) OR (room=NEW.room AND hold=NEW.hold))
BEGIN SELECT RAISE(ABORT,'immutable alpha release'); END;
CREATE TRIGGER IF NOT EXISTS alpha_releases_update BEFORE UPDATE ON alpha_releases
BEGIN SELECT RAISE(ABORT,'immutable alpha release'); END;
CREATE TRIGGER IF NOT EXISTS alpha_releases_delete BEFORE DELETE ON alpha_releases
BEGIN SELECT RAISE(ABORT,'immutable alpha release'); END;
