-- Opt-in, private fixture databases only. Format 2 retains its original unique index.
DROP INDEX one_host_slot;

CREATE TABLE fixture_policy(id INTEGER PRIMARY KEY CHECK(id=1), digest TEXT NOT NULL) STRICT;
CREATE TABLE fixture_admissions(
    ticket INTEGER PRIMARY KEY AUTOINCREMENT,
    room TEXT NOT NULL UNIQUE REFERENCES rooms(id),
    slots INTEGER NOT NULL CHECK(slots BETWEEN 1 AND 8),
    -- 0 queued, 1 granted, 2 stopping (holds resources until cleanup is verified).
    state INTEGER NOT NULL CHECK(state IN (0,1,2))
) STRICT;
CREATE TABLE fixture_seats(
    room TEXT NOT NULL REFERENCES fixture_admissions(room) ON DELETE CASCADE,
    agent TEXT NOT NULL, provider TEXT NOT NULL, account TEXT NOT NULL,
    PRIMARY KEY(room,agent)
) STRICT;
CREATE TABLE fixture_unverified(
    room TEXT NOT NULL, turn TEXT NOT NULL,
    confirmed INTEGER NOT NULL DEFAULT 0 CHECK(confirmed IN (0,1)),
    PRIMARY KEY(room,turn), FOREIGN KEY(room,turn) REFERENCES turns(room,id)
) STRICT;
