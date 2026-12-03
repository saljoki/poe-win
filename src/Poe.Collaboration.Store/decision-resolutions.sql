CREATE TABLE decision_resolutions(room TEXT NOT NULL, key TEXT NOT NULL, data BLOB NOT NULL, approval_seq INTEGER NOT NULL,
    ack BLOB NOT NULL, PRIMARY KEY(room,key), FOREIGN KEY(room,key) REFERENCES decisions(room,key),
    FOREIGN KEY(room,approval_seq) REFERENCES events(room,seq)) STRICT;
CREATE TRIGGER resolutions_replace BEFORE INSERT ON decision_resolutions WHEN EXISTS(
    SELECT 1 FROM decision_resolutions WHERE room=NEW.room AND key=NEW.key)
    BEGIN SELECT RAISE(ABORT,'immutable resolution'); END;
CREATE TRIGGER resolutions_update BEFORE UPDATE ON decision_resolutions BEGIN SELECT RAISE(ABORT,'immutable resolution'); END;
CREATE TRIGGER resolutions_delete BEFORE DELETE ON decision_resolutions BEGIN SELECT RAISE(ABORT,'immutable resolution'); END;
CREATE VIEW decision_history AS SELECT * FROM decisions UNION ALL SELECT * FROM decision_resolutions;
