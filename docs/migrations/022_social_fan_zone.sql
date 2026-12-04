-- 022 (touchline-sync V058, or the next free version after the existing ones, in order): social module, Fan Zone.
-- PENDING: not applied anywhere yet. Phatu applies it after 017-021, in order, as the next Flyway version in touchline-sync,
-- by an owner. (021 is the fantasy player valuation migration; this is the social one that follows it.)
--
-- What:       User basics and Match Insight for the social module (docs/social/README.md, docs/social/match-insight.md):
--             social.author_removals      an author removing their own post or room message: a signed record
--                                         (author_remove), never a delete or a rewrite. Readers see "Removed by the author".
--             social.rooms.closed_at      + private rooms can be renamed, have their invite code reset and be closed by
--                                         their owner (guard_rooms is relaxed for exactly these three columns, private
--                                         rooms only; public rooms and everything else stay frozen).
--             social.room_events          append-only log of those owner actions and of members leaving / rejoining.
--             social.room_members_current the members who haven't left (room_members itself is never changed).
--             social.blocks               append-only block / unblock events; social.blocks_current is the latest per pair.
--             social.reply_seen           append-only "seen replies up to" markers for the replies-to-me badge.
--             social.match_picks          win-prediction picks (home / draw / away), signed (match_pick), before kickoff
--                                         only; the latest pick per fan counts.
--             social.pick_snapshots       the picks frozen at kickoff, one per fixture, signed (pick_snapshot), with each
--                                         prediction source's shares.
-- Why:        Fans could not remove their own words, manage their rooms, block anyone, see their activity or search
--             threads; Match Insight shows fans' win predictions next to the discussion.
-- Depends on: 017-020 (the social schema), app.users.created_at (V014), football.fixtures (V007).
-- Grants:     social_api_user: SELECT and INSERT on the new tables, SELECT on the two views, UPDATE (name, invite_code,
--             closed_at) on social.rooms, SELECT (created_at) on app.users (for the new-account guard). No UPDATE or DELETE
--             on any new table; triggers reject them for every role.
-- How:        an owner account applies it. The social API never applies migrations; until 022 is live the new routes answer
--             503 schema_not_ready and everything else works as before.
-- Re-running: safe. Tables, columns, indexes, triggers and policies are created only if missing, functions and views are
--             CREATE OR REPLACE, constraints are replaced only when they don't already have the new definition, grants are
--             idempotent.

-- ---------------------------------------------------------------------------------------------------------------
-- Ledger record types: + author_remove, match_pick, pick_snapshot
-- ---------------------------------------------------------------------------------------------------------------
DO $$
DECLARE
    def TEXT;
BEGIN
    SELECT pg_get_constraintdef(oid) INTO def FROM pg_constraint WHERE conrelid = 'social.ledger'::regclass AND conname = 'ledger_record_type_check';
    IF def IS NULL OR position('pick_snapshot' IN def) = 0 THEN
        ALTER TABLE social.ledger DROP CONSTRAINT IF EXISTS ledger_record_type_check;
        ALTER TABLE social.ledger ADD CONSTRAINT ledger_record_type_check CHECK (record_type IN
            ('thread', 'post', 'post_revision', 'call', 'call_vote', 'room_message', 'mod_action', 'call_resolution',
             'author_remove', 'match_pick', 'pick_snapshot'));
    END IF;
END $$;

-- ---------------------------------------------------------------------------------------------------------------
-- Author removals
-- ---------------------------------------------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS social.author_removals (
    id            BIGSERIAL PRIMARY KEY,
    target_type   TEXT        NOT NULL CHECK (target_type IN ('post', 'room_message')),
    target_id     BIGINT      NOT NULL,
    author_id     INTEGER     NOT NULL REFERENCES app.users (id),
    created_at    TIMESTAMPTZ NOT NULL,
    content_hash  BYTEA       NOT NULL CHECK (octet_length(content_hash) = 32),
    signature     BYTEA       NOT NULL CHECK (octet_length(signature) = 64),
    key_id        TEXT        NOT NULL,
    ledger_seq    BIGINT      NOT NULL UNIQUE REFERENCES social.ledger (seq),
    CONSTRAINT uq_author_removals_target UNIQUE (target_type, target_id)
);
CREATE INDEX IF NOT EXISTS ix_author_removals_author ON social.author_removals (author_id);

-- Only the author can remove, only their own takes (a Call can never be withdrawn) and room messages.
CREATE OR REPLACE FUNCTION social.check_author_removal_insert() RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog, social AS $$
DECLARE
    owner INTEGER;
    post_kind TEXT;
BEGIN
    IF NEW.target_type = 'post' THEN
        SELECT author_id, kind INTO owner, post_kind FROM social.posts WHERE id = NEW.target_id;
        IF post_kind IS DISTINCT FROM 'take' AND owner IS NOT NULL THEN
            RAISE EXCEPTION 'social.author_removals: only takes can be removed' USING ERRCODE = '23514';
        END IF;
    ELSE
        SELECT author_id INTO owner FROM social.room_messages WHERE id = NEW.target_id;
    END IF;
    IF owner IS NULL THEN
        RAISE EXCEPTION 'social.author_removals: % % does not exist', NEW.target_type, NEW.target_id USING ERRCODE = '23503';
    END IF;
    IF owner <> NEW.author_id THEN
        RAISE EXCEPTION 'social.author_removals: only the author can remove a %', NEW.target_type USING ERRCODE = '42501';
    END IF;
    RETURN NEW;
END $$;

-- ---------------------------------------------------------------------------------------------------------------
-- Private room management
-- ---------------------------------------------------------------------------------------------------------------
ALTER TABLE social.rooms ADD COLUMN IF NOT EXISTS closed_at TIMESTAMPTZ;

-- A private room's owner may rename it, reset its invite code and close it (once, for good). Nothing else changes, and
-- a public room never changes apart from the hidden flags.
CREATE OR REPLACE FUNCTION social.guard_rooms() RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog, social AS $$
BEGIN
    IF (NEW.id, NEW.fixture_id, NEW.kind, NEW.owner_id, NEW.created_at)
       IS DISTINCT FROM
       (OLD.id, OLD.fixture_id, OLD.kind, OLD.owner_id, OLD.created_at) THEN
        RAISE EXCEPTION 'social.rooms: only the name, invite code, closed time and hidden flags can change' USING ERRCODE = '42501';
    END IF;
    IF (NEW.name, NEW.invite_code, NEW.closed_at) IS DISTINCT FROM (OLD.name, OLD.invite_code, OLD.closed_at) THEN
        IF OLD.kind <> 'private' THEN
            RAISE EXCEPTION 'social.rooms: a public room can''t be renamed, re-coded or closed' USING ERRCODE = '42501';
        END IF;
        IF OLD.closed_at IS NOT NULL THEN
            RAISE EXCEPTION 'social.rooms: a closed room stays as it is' USING ERRCODE = '42501';
        END IF;
    END IF;
    RETURN NEW;
END $$;

CREATE TABLE IF NOT EXISTS social.room_events (
    id          BIGSERIAL PRIMARY KEY,
    room_id     BIGINT      NOT NULL REFERENCES social.rooms (id),
    actor_id    INTEGER     NOT NULL REFERENCES app.users (id),
    kind        TEXT        NOT NULL CHECK (kind IN ('rename', 'reset_code', 'close', 'leave', 'rejoin')),
    detail      TEXT        CHECK (detail IS NULL OR char_length(detail) <= 60),
    created_at  TIMESTAMPTZ NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS ix_room_events_member ON social.room_events (room_id, actor_id, id DESC) WHERE kind IN ('leave', 'rejoin');

-- Members who haven't left: their latest leave/rejoin event isn't a leave. room_members itself is never changed.
CREATE OR REPLACE VIEW social.room_members_current WITH (security_invoker = true) AS
SELECT m.room_id, m.user_id, m.joined_at
FROM social.room_members m
WHERE COALESCE((SELECT e.kind FROM social.room_events e
                WHERE e.room_id = m.room_id AND e.actor_id = m.user_id AND e.kind IN ('leave', 'rejoin')
                ORDER BY e.id DESC LIMIT 1), 'rejoin') <> 'leave';

-- ---------------------------------------------------------------------------------------------------------------
-- Blocks (private to the blocker)
-- ---------------------------------------------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS social.blocks (
    id          BIGSERIAL PRIMARY KEY,
    blocker_id  INTEGER     NOT NULL REFERENCES app.users (id),
    blocked_id  INTEGER     NOT NULL REFERENCES app.users (id),
    action      TEXT        NOT NULL CHECK (action IN ('block', 'unblock')),
    created_at  TIMESTAMPTZ NOT NULL DEFAULT now(),
    CONSTRAINT ck_blocks_not_self CHECK (blocker_id <> blocked_id)
);
CREATE INDEX IF NOT EXISTS ix_blocks_pair ON social.blocks (blocker_id, blocked_id, id DESC);
CREATE INDEX IF NOT EXISTS ix_blocks_blocked ON social.blocks (blocked_id);

CREATE OR REPLACE VIEW social.blocks_current WITH (security_invoker = true) AS
SELECT latest.blocker_id, latest.blocked_id, latest.created_at
FROM (
    SELECT DISTINCT ON (b.blocker_id, b.blocked_id) b.blocker_id, b.blocked_id, b.action, b.created_at
    FROM social.blocks b
    ORDER BY b.blocker_id, b.blocked_id, b.id DESC
) latest
WHERE latest.action = 'block';

-- ---------------------------------------------------------------------------------------------------------------
-- Replies to me: seen markers
-- ---------------------------------------------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS social.reply_seen (
    id            BIGSERIAL PRIMARY KEY,
    user_id       INTEGER     NOT NULL REFERENCES app.users (id),
    seen_post_id  BIGINT      NOT NULL,
    created_at    TIMESTAMPTZ NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS ix_reply_seen_user ON social.reply_seen (user_id, id DESC);

-- ---------------------------------------------------------------------------------------------------------------
-- Match Insight: picks and the kickoff snapshot
-- ---------------------------------------------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS social.match_picks (
    id            BIGSERIAL PRIMARY KEY,
    fixture_id    INTEGER     NOT NULL,
    user_id       INTEGER     NOT NULL REFERENCES app.users (id),
    pick          TEXT        NOT NULL CHECK (pick IN ('home', 'draw', 'away')),
    created_at    TIMESTAMPTZ NOT NULL,
    content_hash  BYTEA       NOT NULL CHECK (octet_length(content_hash) = 32),
    signature     BYTEA       NOT NULL CHECK (octet_length(signature) = 64),
    key_id        TEXT        NOT NULL,
    ledger_seq    BIGINT      NOT NULL UNIQUE REFERENCES social.ledger (seq)
);
CREATE INDEX IF NOT EXISTS ix_match_picks_fixture_user ON social.match_picks (fixture_id, user_id, id DESC);
CREATE INDEX IF NOT EXISTS ix_match_picks_user ON social.match_picks (user_id);

-- Picks only before kickoff, while the fixture hasn't started (the same states that take Calls).
CREATE OR REPLACE FUNCTION social.check_pick_insert() RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog, social AS $$
DECLARE
    kickoff TIMESTAMPTZ;
    state SMALLINT;
BEGIN
    SELECT starting_at, state_id INTO kickoff, state FROM football.fixtures WHERE id = NEW.fixture_id;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'social.match_picks: fixture % does not exist', NEW.fixture_id USING ERRCODE = '23503';
    END IF;
    IF kickoff IS NULL OR clock_timestamp() >= kickoff OR NOT social.fixture_not_started(state) THEN
        RAISE EXCEPTION 'social.match_picks: picks are locked at kickoff' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END $$;

CREATE TABLE IF NOT EXISTS social.pick_snapshots (
    id             BIGSERIAL PRIMARY KEY,
    fixture_id     INTEGER     NOT NULL UNIQUE,
    home           INTEGER     NOT NULL CHECK (home >= 0),
    draw           INTEGER     NOT NULL CHECK (draw >= 0),
    away           INTEGER     NOT NULL CHECK (away >= 0),
    total          INTEGER     NOT NULL CHECK (total >= 0),
    counted_total  INTEGER     NOT NULL CHECK (counted_total >= 0),
    sources        JSONB       NOT NULL,
    taken_at       TIMESTAMPTZ NOT NULL,
    content_hash   BYTEA       NOT NULL CHECK (octet_length(content_hash) = 32),
    signature      BYTEA       NOT NULL CHECK (octet_length(signature) = 64),
    key_id         TEXT        NOT NULL,
    ledger_seq     BIGINT      NOT NULL UNIQUE REFERENCES social.ledger (seq),
    CONSTRAINT ck_pick_snapshots_counts CHECK (home + draw + away = counted_total AND counted_total <= total)
);

-- A snapshot is taken at or after kickoff, at the real time it's written.
CREATE OR REPLACE FUNCTION social.check_pick_snapshot_insert() RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog, social AS $$
DECLARE
    kickoff TIMESTAMPTZ;
BEGIN
    SELECT starting_at INTO kickoff FROM football.fixtures WHERE id = NEW.fixture_id;
    IF kickoff IS NULL OR NEW.taken_at < kickoff THEN
        RAISE EXCEPTION 'social.pick_snapshots: a snapshot is taken after kickoff' USING ERRCODE = '23514';
    END IF;
    IF NEW.taken_at < clock_timestamp() - interval '2 minutes' OR NEW.taken_at > clock_timestamp() + interval '1 minute' THEN
        RAISE EXCEPTION 'social.pick_snapshots: taken_at must be the current time' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END $$;

-- ---------------------------------------------------------------------------------------------------------------
-- Triggers
-- ---------------------------------------------------------------------------------------------------------------
DO $$
DECLARE
    t TEXT;
BEGIN
    -- Every new table: no updates, deletes or truncates, for any role that doesn't drop the triggers first.
    FOREACH t IN ARRAY ARRAY['author_removals', 'room_events', 'blocks', 'reply_seen', 'match_picks', 'pick_snapshots'] LOOP
        IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_no_update' AND tgrelid = format('social.%I', t)::regclass) THEN
            EXECUTE format('CREATE TRIGGER trg_no_update BEFORE UPDATE ON social.%I FOR EACH ROW EXECUTE FUNCTION social.reject_change()', t);
        END IF;
        IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_no_delete' AND tgrelid = format('social.%I', t)::regclass) THEN
            EXECUTE format('CREATE TRIGGER trg_no_delete BEFORE DELETE ON social.%I FOR EACH ROW EXECUTE FUNCTION social.reject_change()', t);
        END IF;
        IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_no_truncate' AND tgrelid = format('social.%I', t)::regclass) THEN
            EXECUTE format('CREATE TRIGGER trg_no_truncate BEFORE TRUNCATE ON social.%I FOR EACH STATEMENT EXECUTE FUNCTION social.reject_change()', t);
        END IF;
    END LOOP;

    -- Signed rows carry the real time they were written and point at their own ledger entry.
    FOREACH t IN ARRAY ARRAY['author_removals', 'match_picks'] LOOP
        IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_current_time' AND tgrelid = format('social.%I', t)::regclass) THEN
            EXECUTE format('CREATE TRIGGER trg_current_time BEFORE INSERT ON social.%I FOR EACH ROW EXECUTE FUNCTION social.require_current_time()', t);
        END IF;
    END LOOP;
    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_ledger_ref' AND tgrelid = 'social.author_removals'::regclass) THEN
        CREATE TRIGGER trg_ledger_ref BEFORE INSERT ON social.author_removals FOR EACH ROW EXECUTE FUNCTION social.check_ledger_ref('author_remove');
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_ledger_ref' AND tgrelid = 'social.match_picks'::regclass) THEN
        CREATE TRIGGER trg_ledger_ref BEFORE INSERT ON social.match_picks FOR EACH ROW EXECUTE FUNCTION social.check_ledger_ref('match_pick');
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_ledger_ref' AND tgrelid = 'social.pick_snapshots'::regclass) THEN
        CREATE TRIGGER trg_ledger_ref BEFORE INSERT ON social.pick_snapshots FOR EACH ROW EXECUTE FUNCTION social.check_ledger_ref('pick_snapshot');
    END IF;

    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_check_insert' AND tgrelid = 'social.author_removals'::regclass) THEN
        CREATE TRIGGER trg_check_insert BEFORE INSERT ON social.author_removals FOR EACH ROW EXECUTE FUNCTION social.check_author_removal_insert();
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_check_insert' AND tgrelid = 'social.match_picks'::regclass) THEN
        CREATE TRIGGER trg_check_insert BEFORE INSERT ON social.match_picks FOR EACH ROW EXECUTE FUNCTION social.check_pick_insert();
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_check_insert' AND tgrelid = 'social.pick_snapshots'::regclass) THEN
        CREATE TRIGGER trg_check_insert BEFORE INSERT ON social.pick_snapshots FOR EACH ROW EXECUTE FUNCTION social.check_pick_snapshot_insert();
    END IF;
END $$;

-- ---------------------------------------------------------------------------------------------------------------
-- Grants and row-level security
-- ---------------------------------------------------------------------------------------------------------------
GRANT SELECT, INSERT ON social.author_removals, social.room_events, social.blocks, social.reply_seen,
    social.match_picks, social.pick_snapshots TO social_api_user;
GRANT SELECT ON social.room_members_current, social.blocks_current TO social_api_user;
GRANT UPDATE (name, invite_code, closed_at) ON social.rooms TO social_api_user;
GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA social TO social_api_user;
GRANT SELECT ON football.competitions, football.seasons, football.teams, football.fixtures TO social_api_user;
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'app' AND table_name = 'users' AND column_name = 'created_at') THEN
        GRANT SELECT (created_at) ON app.users TO social_api_user;
    END IF;
END $$;

DO $$
DECLARE
    t TEXT;
BEGIN
    FOREACH t IN ARRAY ARRAY['author_removals', 'room_events', 'blocks', 'reply_seen', 'match_picks', 'pick_snapshots'] LOOP
        EXECUTE format('ALTER TABLE social.%I ENABLE ROW LEVEL SECURITY', t);
        IF NOT EXISTS (SELECT 1 FROM pg_policies WHERE schemaname = 'social' AND tablename = t AND policyname = 'social_api_access') THEN
            EXECUTE format('CREATE POLICY social_api_access ON social.%I FOR ALL TO social_api_user USING (true) WITH CHECK (true)', t);
        END IF;
    END LOOP;
END $$;
