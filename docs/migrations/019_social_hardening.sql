-- 019 (touchline-sync V055, or the next free version after V052, in order): social module, hardening after the 2026-11-28 review.
-- PENDING: not applied anywhere yet. Phatu applies 017-020 in order as Flyway versions in touchline-sync, by an owner.
-- Moved unchanged from TouchlineZA-dev/social_interactive v0.2.0 (a54dc29) docs/migrations/003_hardening.sql; only these header lines
-- are new. In the original header below, social migration 001 is 017 here, 002 is 018, 003 is 019 and 004 is 020.
--
-- 003: hardening after the independent review (docs/audits/review-2026-11-28.md).
--
-- What:       M2  Calls and votes lock at the EARLIER of the stored lock and the fixture's current kickoff, and only while
--                 the fixture is in a not-started state (NS 1, TBA 13, DELAYED 16, or no state yet).
--             M3  A signed, append-only social.call_resolutions record per resolved Call (record type call_resolution,
--                 in the thread's chain); a Call can only be resolved together with its resolution row, whose points must
--                 match the Call Score formula (BasePoints 10) and stay within -10..20.
--             M4  social.calls.verification_failed_at flags Calls that fail verification, so resolution skips them.
--             M5  social.chain_verification (how far each chain has been verified) and social.integrity_failures (what
--                 failed), for the background verifier; system moderator actions (integrity_hide, no moderator).
--             L5  mod action action_report (a report resolved by hiding a target that was already hidden).
--             L7  Triggers back up API-only rules: every published row must point at ITS OWN ledger entry (type, id and
--                 content hash); a reply's parent is a top-level post in the same thread; a revision is by the post's
--                 author, of a take, within the edit window; a Call's post is a call post by the same author in the
--                 fixture's match thread.
--             I1  Every function in the social schema runs with search_path = pg_catalog, social.
--             I3  Guard triggers on social.checkpoints and social.reports for every role.
-- Why:        each item closes a finding from the 2026-11-28 review (see the finding ids above).
-- Depends on: 001 and 002.
-- How:        the next Flyway version after 002 in touchline-sync/db/migrations (needs sync team), applied by an owner
--             account. The social API never applies migrations; until 003 is live it refuses to resolve Calls
--             (503 schema_not_ready) and the integrity verifier stays idle, and everything else works as before.
-- Re-running: safe. Tables, columns and constraints are created only if missing, functions are CREATE OR REPLACE,
--             constraints are replaced only when they don't already have the new definition, grants are idempotent.
-- Note:       the edit window (15 minutes) and the Call Score base (10 points) are written into the triggers below; if
--             SocialRules.EditWindowMinutes or BasePoints change, these need a new migration.

-- ---------------------------------------------------------------------------------------------------------------
-- Helpers
-- ---------------------------------------------------------------------------------------------------------------
CREATE OR REPLACE FUNCTION social.fixture_not_started(state SMALLINT) RETURNS BOOLEAN
    LANGUAGE sql IMMUTABLE SET search_path = pg_catalog, social AS $$
    SELECT state IS NULL OR state IN (1, 13, 16)
$$;

-- The Call Score formula (Core CallScore, BasePoints 10): won 10 x (1 + disagree share) x confidence/100, lost
-- -10 x confidence/100, void 0; the share is rounded to 4 places and the points to 2, half away from zero.
CREATE OR REPLACE FUNCTION social.expected_points(status TEXT, confidence SMALLINT, agree INTEGER, disagree INTEGER) RETURNS NUMERIC
    LANGUAGE plpgsql IMMUTABLE SET search_path = pg_catalog, social AS $$
DECLARE
    share NUMERIC;
BEGIN
    share := CASE WHEN agree + disagree = 0 THEN 0 ELSE round(disagree::numeric / (agree + disagree), 4) END;
    RETURN CASE status
        WHEN 'won' THEN round(10 * (1 + share) * confidence::numeric / 100, 2)
        WHEN 'lost' THEN -round(10 * confidence::numeric / 100, 2)
        ELSE 0
    END;
END $$;

-- The moment a Call locks: its stored locks_at, or the fixture's current kickoff if the sync has brought it forward (M2).
CREATE OR REPLACE FUNCTION social.call_effective_lock(call_id BIGINT) RETURNS TIMESTAMPTZ
    LANGUAGE sql STABLE SET search_path = pg_catalog, social AS $$
    SELECT LEAST(c.locks_at, COALESCE(f.starting_at, c.locks_at))
    FROM social.calls c LEFT JOIN football.fixtures f ON f.id = c.fixture_id
    WHERE c.id = call_id
$$;

-- ---------------------------------------------------------------------------------------------------------------
-- New tables
-- ---------------------------------------------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS social.call_resolutions (
    id              BIGSERIAL PRIMARY KEY,
    call_id         BIGINT       NOT NULL UNIQUE REFERENCES social.calls (id),
    status          TEXT         NOT NULL CHECK (status IN ('won', 'lost', 'void')),
    outcome_detail  TEXT         NOT NULL CHECK (char_length(outcome_detail) BETWEEN 1 AND 100),
    agree_count     INTEGER      NOT NULL CHECK (agree_count >= 0),
    disagree_count  INTEGER      NOT NULL CHECK (disagree_count >= 0),
    late_votes      INTEGER      NOT NULL CHECK (late_votes >= 0),
    invalid_votes   INTEGER      NOT NULL CHECK (invalid_votes >= 0),
    points          NUMERIC(8, 2) NOT NULL CHECK (points BETWEEN -10 AND 20),
    created_at      TIMESTAMPTZ  NOT NULL,
    content_hash    BYTEA        NOT NULL CHECK (octet_length(content_hash) = 32),
    signature       BYTEA        NOT NULL CHECK (octet_length(signature) = 64),
    key_id          TEXT         NOT NULL,
    ledger_seq      BIGINT       NOT NULL UNIQUE REFERENCES social.ledger (seq)
);

ALTER TABLE social.calls ADD COLUMN IF NOT EXISTS resolution_id BIGINT REFERENCES social.call_resolutions (id);
ALTER TABLE social.calls ADD COLUMN IF NOT EXISTS verification_failed_at TIMESTAMPTZ;
CREATE INDEX IF NOT EXISTS ix_calls_open_keyset ON social.calls (locks_at, id) WHERE status = 'open' AND verification_failed_at IS NULL;

-- How far the background verifier has checked each chain (resumes from here).
CREATE TABLE IF NOT EXISTS social.chain_verification (
    chain          TEXT        PRIMARY KEY,
    verified_seq   BIGINT      NOT NULL,
    verified_hash  BYTEA       NOT NULL CHECK (octet_length(verified_hash) = 32),
    checked_at     TIMESTAMPTZ NOT NULL
);

-- Every record that failed verification (append-only).
CREATE TABLE IF NOT EXISTS social.integrity_failures (
    id           BIGSERIAL   PRIMARY KEY,
    seq          BIGINT      NOT NULL REFERENCES social.ledger (seq),
    chain        TEXT        NOT NULL,
    record_type  TEXT        NOT NULL,
    record_id    BIGINT      NOT NULL,
    problem      TEXT        NOT NULL,
    action_id    BIGINT      REFERENCES social.mod_actions (id),
    detected_at  TIMESTAMPTZ NOT NULL DEFAULT now(),
    CONSTRAINT uq_integrity_failures_record UNIQUE (record_type, record_id)
);

-- ---------------------------------------------------------------------------------------------------------------
-- Constraints widened or added
-- ---------------------------------------------------------------------------------------------------------------
DO $$
DECLARE
    def TEXT;
BEGIN
    -- Ledger record types: + call_resolution.
    SELECT pg_get_constraintdef(oid) INTO def FROM pg_constraint WHERE conrelid = 'social.ledger'::regclass AND conname = 'ledger_record_type_check';
    IF def IS NULL OR position('call_resolution' IN def) = 0 THEN
        ALTER TABLE social.ledger DROP CONSTRAINT IF EXISTS ledger_record_type_check;
        ALTER TABLE social.ledger ADD CONSTRAINT ledger_record_type_check CHECK (record_type IN
            ('thread', 'post', 'post_revision', 'call', 'call_vote', 'room_message', 'mod_action', 'call_resolution'));
    END IF;

    -- Mod actions: + integrity_hide (system, no moderator) and action_report.
    SELECT pg_get_constraintdef(oid) INTO def FROM pg_constraint WHERE conrelid = 'social.mod_actions'::regclass AND conname = 'mod_actions_action_check';
    IF def IS NULL OR position('integrity_hide' IN def) = 0 THEN
        ALTER TABLE social.mod_actions DROP CONSTRAINT IF EXISTS mod_actions_action_check;
        ALTER TABLE social.mod_actions ADD CONSTRAINT mod_actions_action_check CHECK (action IN
            ('hide', 'unhide', 'dismiss_report', 'reveal_reporter', 'action_report', 'integrity_hide'));
    END IF;
    ALTER TABLE social.mod_actions ALTER COLUMN moderator_id DROP NOT NULL;
    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'social.mod_actions'::regclass AND conname = 'ck_mod_actions_system') THEN
        ALTER TABLE social.mod_actions ADD CONSTRAINT ck_mod_actions_system CHECK ((moderator_id IS NULL) = (action = 'integrity_hide'));
    END IF;

    -- Call points can never leave the formula's range (M3).
    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'social.calls'::regclass AND conname = 'ck_calls_points_range') THEN
        ALTER TABLE social.calls ADD CONSTRAINT ck_calls_points_range CHECK (points IS NULL OR points BETWEEN -10 AND 20);
    END IF;
END $$;

-- ---------------------------------------------------------------------------------------------------------------
-- Trigger functions (replacing 001's where named the same)
-- ---------------------------------------------------------------------------------------------------------------

-- M2 + L7: a new Call must be before the real kickoff, while the fixture hasn't started, on its own call post.
CREATE OR REPLACE FUNCTION social.check_call_insert() RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog, social AS $$
DECLARE
    f RECORD;
    p RECORD;
BEGIN
    SELECT starting_at, state_id INTO f FROM football.fixtures WHERE id = NEW.fixture_id;
    IF NOT FOUND OR f.starting_at IS NULL THEN
        RAISE EXCEPTION 'social.calls: fixture % has no kickoff time', NEW.fixture_id USING ERRCODE = '23514';
    END IF;
    IF NEW.locks_at <> f.starting_at THEN
        RAISE EXCEPTION 'social.calls: locks_at must be the fixture''s kickoff (%)', f.starting_at USING ERRCODE = '23514';
    END IF;
    IF clock_timestamp() >= f.starting_at OR NOT social.fixture_not_started(f.state_id) THEN
        RAISE EXCEPTION 'social.calls: fixture % has kicked off; Calls are locked', NEW.fixture_id USING ERRCODE = '23514';
    END IF;
    IF NEW.status <> 'open' OR NEW.resolved_at IS NOT NULL OR NEW.points IS NOT NULL OR NEW.resolution_id IS NOT NULL THEN
        RAISE EXCEPTION 'social.calls: a new Call must be open' USING ERRCODE = '23514';
    END IF;
    SELECT po.author_id, po.kind, t.kind AS thread_kind, t.fixture_id INTO p
    FROM social.posts po JOIN social.threads t ON t.id = po.thread_id WHERE po.id = NEW.post_id;
    IF NOT FOUND OR p.kind <> 'call' OR p.author_id <> NEW.author_id OR p.thread_kind <> 'match' OR p.fixture_id <> NEW.fixture_id THEN
        RAISE EXCEPTION 'social.calls: a Call''s post must be a call post by the same author in the fixture''s match thread' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END $$;

-- M2: votes lock at LEAST(locks_at, the fixture's current kickoff) and only while the fixture hasn't started.
CREATE OR REPLACE FUNCTION social.check_call_vote_insert() RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog, social AS $$
DECLARE
    c RECORD;
BEGIN
    SELECT ca.author_id, ca.locks_at, ca.status, f.starting_at, f.state_id INTO c
    FROM social.calls ca LEFT JOIN football.fixtures f ON f.id = ca.fixture_id WHERE ca.id = NEW.call_id;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'social.call_votes: Call % does not exist', NEW.call_id USING ERRCODE = '23503';
    END IF;
    IF c.status <> 'open' OR clock_timestamp() >= LEAST(c.locks_at, COALESCE(c.starting_at, c.locks_at))
       OR NOT social.fixture_not_started(c.state_id) THEN
        RAISE EXCEPTION 'social.call_votes: Call % is locked', NEW.call_id USING ERRCODE = '23514';
    END IF;
    IF c.author_id = NEW.user_id THEN
        RAISE EXCEPTION 'social.call_votes: you can''t vote on your own Call' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END $$;

-- M3: a Call is resolved only together with its signed resolution row, which must agree with it exactly.
CREATE OR REPLACE FUNCTION social.guard_calls() RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog, social AS $$
DECLARE
    r RECORD;
BEGIN
    IF (NEW.id, NEW.post_id, NEW.author_id, NEW.fixture_id, NEW.template, NEW.params, NEW.confidence, NEW.locks_at,
        NEW.created_at, NEW.content_hash, NEW.signature, NEW.key_id, NEW.ledger_seq)
       IS DISTINCT FROM
       (OLD.id, OLD.post_id, OLD.author_id, OLD.fixture_id, OLD.template, OLD.params, OLD.confidence, OLD.locks_at,
        OLD.created_at, OLD.content_hash, OLD.signature, OLD.key_id, OLD.ledger_seq) THEN
        RAISE EXCEPTION 'social.calls: a Call can''t be edited' USING ERRCODE = '42501';
    END IF;
    IF OLD.status <> 'open' AND
       (NEW.status, NEW.outcome_detail, NEW.resolved_at, NEW.points, NEW.agree_count, NEW.disagree_count, NEW.resolution_id)
       IS DISTINCT FROM
       (OLD.status, OLD.outcome_detail, OLD.resolved_at, OLD.points, OLD.agree_count, OLD.disagree_count, OLD.resolution_id) THEN
        RAISE EXCEPTION 'social.calls: Call % is already resolved', OLD.id USING ERRCODE = '42501';
    END IF;
    IF NEW.status <> 'open' AND clock_timestamp() < COALESCE(social.call_effective_lock(OLD.id), OLD.locks_at) THEN
        RAISE EXCEPTION 'social.calls: Call % can''t be resolved before kickoff', OLD.id USING ERRCODE = '23514';
    END IF;
    IF OLD.status = 'open' AND NEW.status = 'open' AND NEW.resolution_id IS NOT NULL THEN
        RAISE EXCEPTION 'social.calls: an open Call has no resolution' USING ERRCODE = '23514';
    END IF;
    IF OLD.status = 'open' AND NEW.status <> 'open' THEN
        SELECT * INTO r FROM social.call_resolutions WHERE id = NEW.resolution_id;
        IF NOT FOUND OR r.call_id <> NEW.id OR r.status <> NEW.status OR r.points <> NEW.points
           OR r.agree_count IS DISTINCT FROM NEW.agree_count OR r.disagree_count IS DISTINCT FROM NEW.disagree_count
           OR r.outcome_detail IS DISTINCT FROM NEW.outcome_detail THEN
            RAISE EXCEPTION 'social.calls: Call % can only be resolved with its signed resolution record', OLD.id USING ERRCODE = '23514';
        END IF;
    END IF;
    RETURN NEW;
END $$;

-- M3: a resolution row is for an open Call past its lock, once, with points from the formula.
CREATE OR REPLACE FUNCTION social.check_call_resolution_insert() RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog, social AS $$
DECLARE
    c RECORD;
BEGIN
    SELECT status, confidence, locks_at INTO c FROM social.calls WHERE id = NEW.call_id;
    IF NOT FOUND OR c.status <> 'open' THEN
        RAISE EXCEPTION 'social.call_resolutions: Call % isn''t open', NEW.call_id USING ERRCODE = '23514';
    END IF;
    IF clock_timestamp() < COALESCE(social.call_effective_lock(NEW.call_id), c.locks_at) THEN
        RAISE EXCEPTION 'social.call_resolutions: Call % can''t be resolved before kickoff', NEW.call_id USING ERRCODE = '23514';
    END IF;
    IF NEW.points <> social.expected_points(NEW.status, c.confidence, NEW.agree_count, NEW.disagree_count) THEN
        RAISE EXCEPTION 'social.call_resolutions: points % don''t match the Call Score formula', NEW.points USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END $$;

-- L7: a published row must point at its own ledger entry (record type, id and content hash).
CREATE OR REPLACE FUNCTION social.check_ledger_ref() RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog, social AS $$
DECLARE
    e RECORD;
BEGIN
    SELECT record_type, record_id, content_hash INTO e FROM social.ledger WHERE seq = NEW.ledger_seq;
    IF NOT FOUND OR e.record_type <> TG_ARGV[0] OR e.record_id <> NEW.id OR e.content_hash <> NEW.content_hash THEN
        RAISE EXCEPTION 'social.%: ledger_seq must point at this record''s own ledger entry', TG_TABLE_NAME USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END $$;

-- L7: a reply's parent is a top-level post in the same thread.
CREATE OR REPLACE FUNCTION social.check_post_insert() RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog, social AS $$
DECLARE
    parent RECORD;
BEGIN
    IF NEW.parent_id IS NOT NULL THEN
        SELECT thread_id, parent_id INTO parent FROM social.posts WHERE id = NEW.parent_id;
        IF NOT FOUND OR parent.thread_id <> NEW.thread_id OR parent.parent_id IS NOT NULL THEN
            RAISE EXCEPTION 'social.posts: a reply''s parent must be a top-level post in the same thread' USING ERRCODE = '23514';
        END IF;
    END IF;
    RETURN NEW;
END $$;

-- L7: a revision is by the post's author, of a take, numbered next, within the edit window (15 minutes, plus 1 for clocks).
CREATE OR REPLACE FUNCTION social.check_revision_insert() RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog, social AS $$
DECLARE
    p RECORD;
BEGIN
    SELECT author_id, kind, created_at, revision_count INTO p FROM social.posts WHERE id = NEW.post_id;
    IF NOT FOUND OR p.author_id <> NEW.author_id OR p.kind <> 'take' THEN
        RAISE EXCEPTION 'social.post_revisions: only the author can revise their own take' USING ERRCODE = '23514';
    END IF;
    IF NEW.revision_no <> p.revision_count + 1 THEN
        RAISE EXCEPTION 'social.post_revisions: revision % isn''t the next one', NEW.revision_no USING ERRCODE = '23514';
    END IF;
    IF clock_timestamp() > p.created_at + interval '16 minutes' THEN
        RAISE EXCEPTION 'social.post_revisions: the edit window has closed' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END $$;

-- I3: checkpoints and reports keep what they were written with.
CREATE OR REPLACE FUNCTION social.guard_checkpoints() RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog, social AS $$
BEGIN
    IF (NEW.id, NEW.created_at, NEW.chain_count, NEW.last_seq, NEW.heads, NEW.root_hash, NEW.signature, NEW.key_id)
       IS DISTINCT FROM (OLD.id, OLD.created_at, OLD.chain_count, OLD.last_seq, OLD.heads, OLD.root_hash, OLD.signature, OLD.key_id) THEN
        RAISE EXCEPTION 'social.checkpoints: a checkpoint can''t be changed' USING ERRCODE = '42501';
    END IF;
    RETURN NEW;
END $$;

CREATE OR REPLACE FUNCTION social.guard_reports() RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog, social AS $$
BEGIN
    IF (NEW.id, NEW.target_type, NEW.target_id, NEW.reason, NEW.reporter_lookup, NEW.reporter_enc, NEW.note_enc, NEW.created_at)
       IS DISTINCT FROM (OLD.id, OLD.target_type, OLD.target_id, OLD.reason, OLD.reporter_lookup, OLD.reporter_enc, OLD.note_enc, OLD.created_at) THEN
        RAISE EXCEPTION 'social.reports: only a report''s status can change' USING ERRCODE = '42501';
    END IF;
    RETURN NEW;
END $$;

-- ---------------------------------------------------------------------------------------------------------------
-- Triggers
-- ---------------------------------------------------------------------------------------------------------------
DO $$
DECLARE
    t TEXT;
    refs TEXT[][] := ARRAY[
        ARRAY['threads', 'thread'], ARRAY['posts', 'post'], ARRAY['post_revisions', 'post_revision'], ARRAY['calls', 'call'],
        ARRAY['call_votes', 'call_vote'], ARRAY['room_messages', 'room_message'], ARRAY['mod_actions', 'mod_action'],
        ARRAY['call_resolutions', 'call_resolution']];
    i INT;
BEGIN
    -- New tables: no delete or truncate; the append-only ones can't be updated either.
    FOREACH t IN ARRAY ARRAY['call_resolutions', 'chain_verification', 'integrity_failures'] LOOP
        IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_no_delete' AND tgrelid = format('social.%I', t)::regclass) THEN
            EXECUTE format('CREATE TRIGGER trg_no_delete BEFORE DELETE ON social.%I FOR EACH ROW EXECUTE FUNCTION social.reject_change()', t);
        END IF;
        IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_no_truncate' AND tgrelid = format('social.%I', t)::regclass) THEN
            EXECUTE format('CREATE TRIGGER trg_no_truncate BEFORE TRUNCATE ON social.%I FOR EACH STATEMENT EXECUTE FUNCTION social.reject_change()', t);
        END IF;
    END LOOP;
    FOREACH t IN ARRAY ARRAY['call_resolutions', 'integrity_failures'] LOOP
        IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_no_update' AND tgrelid = format('social.%I', t)::regclass) THEN
            EXECUTE format('CREATE TRIGGER trg_no_update BEFORE UPDATE ON social.%I FOR EACH ROW EXECUTE FUNCTION social.reject_change()', t);
        END IF;
    END LOOP;
    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_current_time' AND tgrelid = 'social.call_resolutions'::regclass) THEN
        CREATE TRIGGER trg_current_time BEFORE INSERT ON social.call_resolutions FOR EACH ROW EXECUTE FUNCTION social.require_current_time();
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_check_insert' AND tgrelid = 'social.call_resolutions'::regclass) THEN
        CREATE TRIGGER trg_check_insert BEFORE INSERT ON social.call_resolutions FOR EACH ROW EXECUTE FUNCTION social.check_call_resolution_insert();
    END IF;

    -- L7: every published table checks its ledger reference.
    FOR i IN 1 .. array_length(refs, 1) LOOP
        IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_ledger_ref' AND tgrelid = format('social.%I', refs[i][1])::regclass) THEN
            EXECUTE format('CREATE TRIGGER trg_ledger_ref BEFORE INSERT ON social.%I FOR EACH ROW EXECUTE FUNCTION social.check_ledger_ref(%L)',
                refs[i][1], refs[i][2]);
        END IF;
    END LOOP;
    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_check_insert' AND tgrelid = 'social.posts'::regclass) THEN
        CREATE TRIGGER trg_check_insert BEFORE INSERT ON social.posts FOR EACH ROW EXECUTE FUNCTION social.check_post_insert();
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_check_insert' AND tgrelid = 'social.post_revisions'::regclass) THEN
        CREATE TRIGGER trg_check_insert BEFORE INSERT ON social.post_revisions FOR EACH ROW EXECUTE FUNCTION social.check_revision_insert();
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_guard' AND tgrelid = 'social.checkpoints'::regclass) THEN
        CREATE TRIGGER trg_guard BEFORE UPDATE ON social.checkpoints FOR EACH ROW EXECUTE FUNCTION social.guard_checkpoints();
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_guard' AND tgrelid = 'social.reports'::regclass) THEN
        CREATE TRIGGER trg_guard BEFORE UPDATE ON social.reports FOR EACH ROW EXECUTE FUNCTION social.guard_reports();
    END IF;
END $$;

-- ---------------------------------------------------------------------------------------------------------------
-- I1: every function in the social schema runs with a fixed search_path (001's included).
-- ---------------------------------------------------------------------------------------------------------------
DO $$
DECLARE
    f RECORD;
BEGIN
    FOR f IN SELECT p.oid::regprocedure AS sig FROM pg_proc p WHERE p.pronamespace = 'social'::regnamespace LOOP
        EXECUTE format('ALTER FUNCTION %s SET search_path = pg_catalog, social', f.sig);
    END LOOP;
END $$;

-- ---------------------------------------------------------------------------------------------------------------
-- Grants and row-level security for the new objects
-- ---------------------------------------------------------------------------------------------------------------
GRANT SELECT, INSERT ON social.call_resolutions, social.integrity_failures TO social_api_user;
GRANT SELECT, INSERT ON social.chain_verification TO social_api_user;
GRANT UPDATE (verified_seq, verified_hash, checked_at) ON social.chain_verification TO social_api_user;
GRANT UPDATE (resolution_id, verification_failed_at) ON social.calls TO social_api_user;
GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA social TO social_api_user;

DO $$
DECLARE
    t TEXT;
BEGIN
    FOREACH t IN ARRAY ARRAY['call_resolutions', 'chain_verification', 'integrity_failures'] LOOP
        EXECUTE format('ALTER TABLE social.%I ENABLE ROW LEVEL SECURITY', t);
        IF NOT EXISTS (SELECT 1 FROM pg_policies WHERE schemaname = 'social' AND tablename = t AND policyname = 'social_api_access') THEN
            EXECUTE format('CREATE POLICY social_api_access ON social.%I FOR ALL TO social_api_user USING (true) WITH CHECK (true)', t);
        END IF;
    END LOOP;
END $$;
