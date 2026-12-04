CREATE TABLE rooms(id TEXT PRIMARY KEY NOT NULL, holds INTEGER NOT NULL CHECK(holds IN (0,1)), data BLOB NOT NULL) STRICT;
CREATE UNIQUE INDEX one_host_slot ON rooms(holds) WHERE holds=1;
CREATE TABLE events(room TEXT NOT NULL REFERENCES rooms(id), seq INTEGER NOT NULL, message TEXT, data BLOB NOT NULL,
    PRIMARY KEY(room,seq), UNIQUE(room,message)) STRICT;
CREATE TRIGGER events_replace BEFORE INSERT ON events WHEN EXISTS(SELECT 1 FROM events
    WHERE room=NEW.room AND (seq=NEW.seq OR message=NEW.message)) BEGIN SELECT RAISE(ABORT,'immutable event'); END;
CREATE TRIGGER events_update BEFORE UPDATE ON events BEGIN SELECT RAISE(ABORT,'immutable event'); END;
CREATE TRIGGER events_delete BEFORE DELETE ON events BEGIN SELECT RAISE(ABORT,'immutable event'); END;
CREATE TABLE receipts(scope TEXT NOT NULL, actor TEXT NOT NULL, key TEXT NOT NULL, operation TEXT NOT NULL,
    digest TEXT NOT NULL, ack BLOB NOT NULL, PRIMARY KEY(scope,actor,key)) STRICT;
CREATE TABLE turns(room TEXT NOT NULL REFERENCES rooms(id), id TEXT NOT NULL, agent TEXT NOT NULL, round INTEGER NOT NULL,
    digest TEXT NOT NULL, disposition INTEGER NOT NULL, completion TEXT, ack BLOB, interrupted INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY(room,id)) STRICT;
CREATE UNIQUE INDEX one_live_turn ON turns(room) WHERE disposition=0;
CREATE TABLE decisions(room TEXT NOT NULL, key TEXT NOT NULL, data BLOB NOT NULL, approval_seq INTEGER NOT NULL,
    ack BLOB NOT NULL, PRIMARY KEY(room,key), FOREIGN KEY(room,approval_seq) REFERENCES events(room,seq)) STRICT;
CREATE TRIGGER decisions_replace BEFORE INSERT ON decisions WHEN EXISTS(SELECT 1 FROM decisions WHERE room=NEW.room AND key=NEW.key)
    BEGIN SELECT RAISE(ABORT,'immutable decision'); END;
CREATE TRIGGER decisions_update BEFORE UPDATE ON decisions BEGIN SELECT RAISE(ABORT,'immutable decision'); END;
CREATE TRIGGER decisions_delete BEFORE DELETE ON decisions BEGIN SELECT RAISE(ABORT,'immutable decision'); END;
CREATE TABLE effects(room TEXT NOT NULL,key TEXT NOT NULL,actor TEXT NOT NULL,digest TEXT NOT NULL,
    token TEXT NOT NULL,disposition INTEGER NOT NULL,result BLOB,PRIMARY KEY(room,key),FOREIGN KEY(room,key) REFERENCES decisions(room,key)) STRICT;
