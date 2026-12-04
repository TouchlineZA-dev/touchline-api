-- 023_social_halftime_awards.sql: social module, half-time switch, Touchline Man of the Match / Man of the Weekend.
--
-- Number:     023, after 022 (022_social_fan_zone.sql). touchline-sync: V059, or the next free version after 022's.
-- What:       social.match_moments         when the API first saw a fixture at half-time / full time (the windows run from it)
--             social.pick_switches         a fan's one half-time switch of their pre-match pick, with a reason (signed)
--             social.halftime_snapshots    the half-time picture frozen when the window closes (signed)
--             social.motm_votes            Man of the Match votes, the latest per fan counts (signed)
--             social.motm_results          the closed Man of the Match result per fixture (signed)
--             social.motw_votes            Man of the Weekend votes per gameweek (signed)
--             social.motw_results          the closed Man of the Weekend result per gameweek (signed)
--             posts.kind gains 'switch' (the auto-post a switch makes in the match thread); six new ledger record types.
-- Depends on: 017-022, football.player_lineups (V021), football.match_events (V013), app.gameweeks (V009) and
--             app.fixture_gameweek_assignments (V043).
-- Grants:     social_api_user: SELECT and INSERT on the new tables; SELECT on football.player_lineups, football.match_events,
--             app.gameweeks and app.fixture_gameweek_assignments. No UPDATE or DELETE on any new table; triggers reject them
--             for every role.
-- How:        an owner account applies it. The social API never applies migrations; until 023 is live the new routes answer
--             503 schema_not_ready and everything else works as before.
-- Re-running: safe (IF NOT EXISTS, guarded constraints and triggers, CREATE OR REPLACE functions, idempotent grants).
-- States:     half-time 3, finished 5 / 7 (after extra time) / 8 (after penalties), as MatchStates in
--             src/Touchline.Social.Core/Football/MatchStates.cs and the sync docs.

-- ---------------------------------------------------------------------------------------------------------------
-- Ledger record types and the switch post kind
-- ---------------------------------------------------------------------------------------------------------------
DO $$
DECLARE
    def TEXT;
BEGIN
    SELECT pg_get_constraintdef(oid) INTO def FROM pg_constraint WHERE conrelid = 'social.ledger'::regclass AND conname = 'ledger_record_type_check';
    IF def IS NULL OR position('motw_result' IN def) = 0 THEN
        ALTER TABLE social.ledger DROP CONSTRAINT IF EXISTS ledger_record_type_check;
        ALTER TABLE social.ledger ADD CONSTRAINT ledger_record_type_check CHECK (record_type IN
            ('thread', 'post', 'post_revision', 'call', 'call_vote', 'room_message', 'mod_action', 'call_resolution',
             'author_remove', 'match_pick', 'pick_snapshot',
             'pick_switch', 'halftime_snapshot', 'motm_vote', 'motm_result', 'motw_vote', 'motw_result'));
    END IF;

    SELECT pg_get_constraintdef(oid) INTO def FROM pg_constraint WHERE conrelid = 'social.posts'::regclass AND conname = 'posts_kind_check';
    IF def IS NULL OR position('switch' IN def) = 0 THEN
        ALTER TABLE social.posts DROP CONSTRAINT IF EXISTS posts_kind_check;
        ALTER TABLE social.posts ADD CONSTRAINT posts_kind_check CHECK (kind IN ('take', 'call', 'switch'));
    END IF;
END $$;

-- ---------------------------------------------------------------------------------------------------------------
-- Match moments
-- ---------------------------------------------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS social.match_moments (
    id          BIGSERIAL PRIMARY KEY,
    fixture_id  INTEGER     NOT NULL,
    moment      TEXT        NOT NULL CHECK (moment IN ('halftime', 'fulltime')),
    created_at  TIMESTAMPTZ NOT NULL DEFAULT now(),
    CONSTRAINT uq_match_moments UNIQUE (fixture_id, moment)
);

-- A moment is recorded only while the fixture is really in it (half-time 3; finished 5, 7 or 8).
CREATE OR REPLACE FUNCTION social.check_match_moment_insert() RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog, social AS $$
DECLARE
    state SMALLINT;
BEGIN
    SELECT state_id INTO state FROM football.fixtures WHERE id = NEW.fixture_id;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'social.match_moments: fixture % does not exist', NEW.fixture_id USING ERRCODE = '23503';
    END IF;
    IF (NEW.moment = 'halftime' AND state IS DISTINCT FROM 3) OR (NEW.moment = 'fulltime' AND (state IS NULL OR state NOT IN (5, 7, 8))) THEN
        RAISE EXCEPTION 'social.match_moments: fixture % isn''t at %', NEW.fixture_id, NEW.moment USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END $$;

-- ---------------------------------------------------------------------------------------------------------------
-- Half-time switch
-- ---------------------------------------------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS social.pick_switches (
    id            BIGSERIAL PRIMARY KEY,
    fixture_id    INTEGER     NOT NULL,
    user_id       INTEGER     NOT NULL REFERENCES app.users (id),
    from_pick     TEXT        NOT NULL CHECK (from_pick IN ('home', 'draw', 'away')),
    to_pick       TEXT        NOT NULL CHECK (to_pick IN ('home', 'draw', 'away')),
    reason        TEXT        NOT NULL CHECK (char_length(reason) BETWEEN 10 AND 280),
    post_id       BIGINT      NOT NULL REFERENCES social.posts (id),
    created_at    TIMESTAMPTZ NOT NULL,
    content_hash  BYTEA       NOT NULL CHECK (octet_length(content_hash) = 32),
    signature     BYTEA       NOT NULL CHECK (octet_length(signature) = 64),
    key_id        TEXT        NOT NULL,
    ledger_seq    BIGINT      NOT NULL UNIQUE REFERENCES social.ledger (seq),
    CONSTRAINT uq_pick_switches_once UNIQUE (fixture_id, user_id),
    CONSTRAINT ck_pick_switches_changed CHECK (from_pick <> to_pick)
);

-- Only at half-time (state 3, once its moment is recorded), and only from the fan's own latest pre-match pick.
CREATE OR REPLACE FUNCTION social.check_pick_switch_insert() RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog, social AS $$
DECLARE
    state SMALLINT;
    latest TEXT;
BEGIN
    SELECT state_id INTO state FROM football.fixtures WHERE id = NEW.fixture_id;
    IF state IS DISTINCT FROM 3 OR NOT EXISTS (SELECT 1 FROM social.match_moments WHERE fixture_id = NEW.fixture_id AND moment = 'halftime') THEN
        RAISE EXCEPTION 'social.pick_switches: switches are only taken at half-time' USING ERRCODE = '23514';
    END IF;
    IF EXISTS (SELECT 1 FROM social.halftime_snapshots WHERE fixture_id = NEW.fixture_id) THEN
        RAISE EXCEPTION 'social.pick_switches: the half-time window has closed' USING ERRCODE = '23514';
    END IF;
    SELECT pick INTO latest FROM social.match_picks WHERE fixture_id = NEW.fixture_id AND user_id = NEW.user_id ORDER BY id DESC LIMIT 1;
    IF latest IS DISTINCT FROM NEW.from_pick THEN
        RAISE EXCEPTION 'social.pick_switches: a switch starts from the fan''s own pre-match pick' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END $$;

CREATE TABLE IF NOT EXISTS social.halftime_snapshots (
    id             BIGSERIAL PRIMARY KEY,
    fixture_id     INTEGER     NOT NULL UNIQUE,
    home_score     SMALLINT,
    away_score     SMALLINT,
    counted_total  INTEGER     NOT NULL CHECK (counted_total >= 0),
    switched       INTEGER     NOT NULL CHECK (switched >= 0),
    detail         TEXT        NOT NULL,   -- canonical JSON, signed as written: before/after split, flows, key events, top reasons
    taken_at       TIMESTAMPTZ NOT NULL,
    content_hash   BYTEA       NOT NULL CHECK (octet_length(content_hash) = 32),
    signature      BYTEA       NOT NULL CHECK (octet_length(signature) = 64),
    key_id         TEXT        NOT NULL,
    ledger_seq     BIGINT      NOT NULL UNIQUE REFERENCES social.ledger (seq),
    CONSTRAINT ck_halftime_snapshots_switched CHECK (switched <= counted_total)
);

CREATE OR REPLACE FUNCTION social.check_halftime_snapshot_insert() RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog, social AS $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM social.match_moments WHERE fixture_id = NEW.fixture_id AND moment = 'halftime') THEN
        RAISE EXCEPTION 'social.halftime_snapshots: the fixture never reached half-time' USING ERRCODE = '23514';
    END IF;
    IF NEW.taken_at < clock_timestamp() - interval '2 minutes' OR NEW.taken_at > clock_timestamp() + interval '1 minute' THEN
        RAISE EXCEPTION 'social.halftime_snapshots: taken_at must be the current time' USING ERRCODE = '22007';
    END IF;
    RETURN NEW;
END $$;

-- ---------------------------------------------------------------------------------------------------------------
-- Touchline Man of the Match
-- ---------------------------------------------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS social.motm_votes (
    id            BIGSERIAL PRIMARY KEY,
    fixture_id    INTEGER     NOT NULL,
    user_id       INTEGER     NOT NULL REFERENCES app.users (id),
    player_id     BIGINT      NOT NULL,   -- the Sportmonks player id, as football.player_lineups and match_events carry it
    created_at    TIMESTAMPTZ NOT NULL,
    content_hash  BYTEA       NOT NULL CHECK (octet_length(content_hash) = 32),
    signature     BYTEA       NOT NULL CHECK (octet_length(signature) = 64),
    key_id        TEXT        NOT NULL,
    ledger_seq    BIGINT      NOT NULL UNIQUE REFERENCES social.ledger (seq)
);
CREATE INDEX IF NOT EXISTS ix_motm_votes_fixture_user ON social.motm_votes (fixture_id, user_id, id DESC);

CREATE OR REPLACE FUNCTION social.check_motm_vote_insert() RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog, social AS $$
DECLARE
    state SMALLINT;
BEGIN
    SELECT state_id INTO state FROM football.fixtures WHERE id = NEW.fixture_id;
    IF state IS NULL OR state NOT IN (5, 7, 8) THEN
        RAISE EXCEPTION 'social.motm_votes: voting opens at full time' USING ERRCODE = '23514';
    END IF;
    IF EXISTS (SELECT 1 FROM social.motm_results WHERE fixture_id = NEW.fixture_id) THEN
        RAISE EXCEPTION 'social.motm_votes: voting has closed' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END $$;

CREATE TABLE IF NOT EXISTS social.motm_results (
    id             BIGSERIAL PRIMARY KEY,
    fixture_id     INTEGER     NOT NULL UNIQUE,
    total_votes    INTEGER     NOT NULL CHECK (total_votes >= 0),
    counted_total  INTEGER     NOT NULL CHECK (counted_total >= 0 AND counted_total <= total_votes),
    detail         TEXT        NOT NULL,   -- canonical JSON, signed as written: winners (ties shared) and the top 3
    closed_at      TIMESTAMPTZ NOT NULL,
    content_hash   BYTEA       NOT NULL CHECK (octet_length(content_hash) = 32),
    signature      BYTEA       NOT NULL CHECK (octet_length(signature) = 64),
    key_id         TEXT        NOT NULL,
    ledger_seq     BIGINT      NOT NULL UNIQUE REFERENCES social.ledger (seq)
);

-- ---------------------------------------------------------------------------------------------------------------
-- Touchline Man of the Weekend
-- ---------------------------------------------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS social.motw_votes (
    id            BIGSERIAL PRIMARY KEY,
    gameweek_id   INTEGER     NOT NULL,
    user_id       INTEGER     NOT NULL REFERENCES app.users (id),
    player_id     BIGINT      NOT NULL,
    created_at    TIMESTAMPTZ NOT NULL,
    content_hash  BYTEA       NOT NULL CHECK (octet_length(content_hash) = 32),
    signature     BYTEA       NOT NULL CHECK (octet_length(signature) = 64),
    key_id        TEXT        NOT NULL,
    ledger_seq    BIGINT      NOT NULL UNIQUE REFERENCES social.ledger (seq)
);
CREATE INDEX IF NOT EXISTS ix_motw_votes_gameweek_user ON social.motw_votes (gameweek_id, user_id, id DESC);

CREATE OR REPLACE FUNCTION social.check_motw_vote_insert() RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog, social AS $$
BEGIN
    IF EXISTS (SELECT 1 FROM social.motw_results WHERE gameweek_id = NEW.gameweek_id) THEN
        RAISE EXCEPTION 'social.motw_votes: voting has closed' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END $$;

CREATE TABLE IF NOT EXISTS social.motw_results (
    id             BIGSERIAL PRIMARY KEY,
    gameweek_id    INTEGER     NOT NULL UNIQUE,
    total_votes    INTEGER     NOT NULL CHECK (total_votes >= 0),
    counted_total  INTEGER     NOT NULL CHECK (counted_total >= 0 AND counted_total <= total_votes),
    detail         TEXT        NOT NULL,
    closed_at      TIMESTAMPTZ NOT NULL,
    content_hash   BYTEA       NOT NULL CHECK (octet_length(content_hash) = 32),
    signature      BYTEA       NOT NULL CHECK (octet_length(signature) = 64),
    key_id         TEXT        NOT NULL,
    ledger_seq     BIGINT      NOT NULL UNIQUE REFERENCES social.ledger (seq)
);

-- Results are written at the real time they close.
CREATE OR REPLACE FUNCTION social.require_current_closed_at() RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog, social AS $$
BEGIN
    IF NEW.closed_at < clock_timestamp() - interval '2 minutes' OR NEW.closed_at > clock_timestamp() + interval '1 minute' THEN
        RAISE EXCEPTION 'social.%: closed_at must be the current time', TG_TABLE_NAME USING ERRCODE = '22007';
    END IF;
    RETURN NEW;
END $$;

-- ---------------------------------------------------------------------------------------------------------------
-- Triggers
-- ---------------------------------------------------------------------------------------------------------------
DO $$
DECLARE
    t TEXT;
    pair TEXT[];
BEGIN
    FOREACH t IN ARRAY ARRAY['match_moments', 'pick_switches', 'halftime_snapshots', 'motm_votes', 'motm_results', 'motw_votes', 'motw_results'] LOOP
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

    FOREACH t IN ARRAY ARRAY['match_moments', 'pick_switches', 'motm_votes', 'motw_votes'] LOOP
        IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_current_time' AND tgrelid = format('social.%I', t)::regclass) THEN
            EXECUTE format('CREATE TRIGGER trg_current_time BEFORE INSERT ON social.%I FOR EACH ROW EXECUTE FUNCTION social.require_current_time()', t);
        END IF;
    END LOOP;
    FOREACH t IN ARRAY ARRAY['motm_results', 'motw_results'] LOOP
        IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_current_time' AND tgrelid = format('social.%I', t)::regclass) THEN
            EXECUTE format('CREATE TRIGGER trg_current_time BEFORE INSERT ON social.%I FOR EACH ROW EXECUTE FUNCTION social.require_current_closed_at()', t);
        END IF;
    END LOOP;

    FOREACH pair SLICE 1 IN ARRAY ARRAY[
        ARRAY['pick_switches', 'pick_switch'], ARRAY['halftime_snapshots', 'halftime_snapshot'], ARRAY['motm_votes', 'motm_vote'],
        ARRAY['motm_results', 'motm_result'], ARRAY['motw_votes', 'motw_vote'], ARRAY['motw_results', 'motw_result']] LOOP
        IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_ledger_ref' AND tgrelid = format('social.%I', pair[1])::regclass) THEN
            EXECUTE format('CREATE TRIGGER trg_ledger_ref BEFORE INSERT ON social.%I FOR EACH ROW EXECUTE FUNCTION social.check_ledger_ref(%L)', pair[1], pair[2]);
        END IF;
    END LOOP;

    FOREACH pair SLICE 1 IN ARRAY ARRAY[
        ARRAY['match_moments', 'check_match_moment_insert'], ARRAY['pick_switches', 'check_pick_switch_insert'],
        ARRAY['halftime_snapshots', 'check_halftime_snapshot_insert'], ARRAY['motm_votes', 'check_motm_vote_insert'],
        ARRAY['motw_votes', 'check_motw_vote_insert']] LOOP
        IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_check_insert' AND tgrelid = format('social.%I', pair[1])::regclass) THEN
            EXECUTE format('CREATE TRIGGER trg_check_insert BEFORE INSERT ON social.%I FOR EACH ROW EXECUTE FUNCTION social.%I()', pair[1], pair[2]);
        END IF;
    END LOOP;
END $$;

-- ---------------------------------------------------------------------------------------------------------------
-- Grants and row-level security
-- ---------------------------------------------------------------------------------------------------------------
GRANT SELECT, INSERT ON social.match_moments, social.pick_switches, social.halftime_snapshots, social.motm_votes, social.motm_results,
    social.motw_votes, social.motw_results TO social_api_user;
GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA social TO social_api_user;
GRANT SELECT ON football.player_lineups, football.match_events, football.players TO social_api_user;
DO $$
BEGIN
    IF to_regclass('app.gameweeks') IS NOT NULL THEN
        GRANT SELECT ON app.gameweeks TO social_api_user;
    END IF;
    IF to_regclass('app.fixture_gameweek_assignments') IS NOT NULL THEN
        GRANT SELECT ON app.fixture_gameweek_assignments TO social_api_user;
    END IF;
END $$;

DO $$
DECLARE
    t TEXT;
BEGIN
    FOREACH t IN ARRAY ARRAY['match_moments', 'pick_switches', 'halftime_snapshots', 'motm_votes', 'motm_results', 'motw_votes', 'motw_results'] LOOP
        EXECUTE format('ALTER TABLE social.%I ENABLE ROW LEVEL SECURITY', t);
        IF NOT EXISTS (SELECT 1 FROM pg_policies WHERE schemaname = 'social' AND tablename = t AND policyname = 'social_api_access') THEN
            EXECUTE format('CREATE POLICY social_api_access ON social.%I FOR ALL TO social_api_user USING (true) WITH CHECK (true)', t);
        END IF;
    END LOOP;
    -- Tables made in the Supabase SQL editor come with row-level security on: give the social role read access.
    FOREACH t IN ARRAY ARRAY['football.player_lineups', 'football.match_events', 'app.gameweeks', 'app.fixture_gameweek_assignments'] LOOP
        IF to_regclass(t) IS NOT NULL AND NOT EXISTS (
            SELECT 1 FROM pg_policies WHERE schemaname || '.' || tablename = t AND policyname = 'social_api_read') THEN
            EXECUTE format('CREATE POLICY social_api_read ON %s FOR SELECT TO social_api_user USING (true)', t);
        END IF;
    END LOOP;
END $$;
