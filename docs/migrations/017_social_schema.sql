-- 017 (touchline-sync V053, or the next free version after V052, in order): social module, schema, social_api_user role (no password: Phatu sets it in the SQL editor), grants, RLS, append-only triggers.
-- PENDING: not applied anywhere yet. Phatu applies 017-020 in order as Flyway versions in touchline-sync, by an owner.
-- Moved unchanged from TouchlineZA-dev/social_interactive v0.2.0 (a54dc29) docs/migrations/001_social_schema.sql; only these header lines
-- are new. In the original header below, social migration 001 is 017 here, 002 is 018, 003 is 019 and 004 is 020.
--
-- 001: the social schema for touchline-social.
--
-- What:       schema `social` (threads, posts, edits, votes, Calls, live rooms, live feed, moderation,
--             reports and the integrity ledger), the login role social_api_user, its grants, row-level
--             security policies and the triggers that keep published content append-only.
-- Why:        the social service (this repo) owns `social`, reads `football` (written by touchline-sync)
--             and a few columns of `app.users` (written by touchline-api), and never calls either service.
-- Depends on: the football schema (V003-V013), app.users with auth_user_id (V033) and, where present,
--             is_admin (V035) and the account columns from V045.
-- How:        becomes the next Flyway version in touchline-sync/db/migrations (needs sync team), applied
--             by an owner account. The social API never applies migrations and never runs DDL.
-- Re-running: safe. Tables, indexes, the role, policies and triggers are created only if missing;
--             functions use CREATE OR REPLACE; grants are idempotent.
--
-- Integrity model (docs/integrity.md):
--   * social_api_user can INSERT and SELECT, but may UPDATE only the columns listed in the grants below
--     (flags and counters). It can never change what someone wrote, and has no DELETE or TRUNCATE.
--   * Triggers reject changes to published columns, deletes and truncates for every role, so a bug or a
--     stolen API password can't rewrite or remove content either.
--   * Calls and Call votes can only be created before kickoff, and every signed row must be stamped with
--     the current time, so nothing can be backdated.
--   * Every published row has a content hash and an ECDSA P-256 signature, and is linked into a hash chain
--     in social.ledger. The database refuses a ledger row that doesn't extend its chain's current head.

CREATE SCHEMA IF NOT EXISTS social;

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'social_api_user') THEN
        -- Created without a password: an admin sets one (ALTER ROLE ... PASSWORD) before first use.
        CREATE ROLE social_api_user LOGIN;
    END IF;
END $$;

-- ---------------------------------------------------------------------------------------------------
-- Ledger: one append-only hash chain per thread, per room, plus "threads" and "mod".
-- entry_hash = SHA-256 over (chain, record_type, record_id, content_hash, prev_hash, created_at);
-- signature  = ECDSA P-256 (IEEE P1363) over entry_hash with the key named by key_id.
-- ---------------------------------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS social.ledger (
    seq           BIGSERIAL PRIMARY KEY,
    chain         TEXT        NOT NULL CHECK (chain ~ '^[a-z]+(:[0-9]+)?$'),
    record_type   TEXT        NOT NULL CHECK (record_type IN ('thread', 'post', 'post_revision', 'call', 'call_vote', 'room_message', 'mod_action')),
    record_id     BIGINT      NOT NULL,
    content_hash  BYTEA       NOT NULL CHECK (octet_length(content_hash) = 32),
    prev_hash     BYTEA       NOT NULL CHECK (octet_length(prev_hash) = 32),
    entry_hash    BYTEA       NOT NULL CHECK (octet_length(entry_hash) = 32),
    signature     BYTEA       NOT NULL CHECK (octet_length(signature) = 64),
    key_id        TEXT        NOT NULL,
    created_at    TIMESTAMPTZ NOT NULL,
    -- No forks: two entries can't claim the same predecessor in one chain.
    CONSTRAINT uq_ledger_chain_prev UNIQUE (chain, prev_hash),
    CONSTRAINT uq_ledger_entry_hash UNIQUE (entry_hash),
    CONSTRAINT uq_ledger_record UNIQUE (record_type, record_id)
);
CREATE INDEX IF NOT EXISTS ix_ledger_chain_seq ON social.ledger (chain, seq);

-- ---------------------------------------------------------------------------------------------------
-- Threads and posts
-- ---------------------------------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS social.threads (
    id             BIGSERIAL PRIMARY KEY,
    kind           TEXT        NOT NULL CHECK (kind IN ('match', 'team', 'player', 'open')),
    title          TEXT        NOT NULL CHECK (char_length(title) BETWEEN 1 AND 120),
    -- football ids (football.fixtures.id, football.teams.id, football.players.id). No FKs: the sync
    -- worker owns football rows.
    fixture_id     INTEGER,
    team_id        INTEGER,
    player_id      INTEGER,
    -- NULL for match, team and player threads, which the service opens itself.
    created_by     INTEGER REFERENCES app.users (id),
    created_at     TIMESTAMPTZ NOT NULL,
    content_hash   BYTEA       NOT NULL CHECK (octet_length(content_hash) = 32),
    signature      BYTEA       NOT NULL CHECK (octet_length(signature) = 64),
    key_id         TEXT        NOT NULL,
    ledger_seq     BIGINT      NOT NULL UNIQUE REFERENCES social.ledger (seq),
    post_count     INTEGER     NOT NULL DEFAULT 0,
    last_post_at   TIMESTAMPTZ,
    is_hidden      BOOLEAN     NOT NULL DEFAULT false,
    hidden_at      TIMESTAMPTZ,
    hidden_by      INTEGER,
    hidden_reason  TEXT,
    CONSTRAINT ck_threads_match_fixture CHECK ((kind = 'match') = (fixture_id IS NOT NULL)),
    CONSTRAINT ck_threads_team CHECK ((kind = 'team') = (team_id IS NOT NULL)),
    CONSTRAINT ck_threads_player CHECK ((kind = 'player') = (player_id IS NOT NULL)),
    CONSTRAINT ck_threads_open_author CHECK ((kind = 'open') = (created_by IS NOT NULL))
);
CREATE UNIQUE INDEX IF NOT EXISTS uq_threads_match ON social.threads (fixture_id) WHERE kind = 'match';
CREATE UNIQUE INDEX IF NOT EXISTS uq_threads_team ON social.threads (team_id) WHERE kind = 'team';
CREATE UNIQUE INDEX IF NOT EXISTS uq_threads_player ON social.threads (player_id) WHERE kind = 'player';
CREATE INDEX IF NOT EXISTS ix_threads_last_post ON social.threads (last_post_at DESC NULLS LAST);

CREATE TABLE IF NOT EXISTS social.posts (
    id              BIGSERIAL PRIMARY KEY,
    thread_id       BIGINT      NOT NULL REFERENCES social.threads (id),
    parent_id       BIGINT REFERENCES social.posts (id),
    author_id       INTEGER     NOT NULL REFERENCES app.users (id),
    kind            TEXT        NOT NULL CHECK (kind IN ('take', 'call')),
    body            TEXT        NOT NULL CHECK (char_length(body) BETWEEN 1 AND 4000),
    created_at      TIMESTAMPTZ NOT NULL,
    content_hash    BYTEA       NOT NULL CHECK (octet_length(content_hash) = 32),
    signature       BYTEA       NOT NULL CHECK (octet_length(signature) = 64),
    key_id          TEXT        NOT NULL,
    ledger_seq      BIGINT      NOT NULL UNIQUE REFERENCES social.ledger (seq),
    revision_count  INTEGER     NOT NULL DEFAULT 0,
    edited_at       TIMESTAMPTZ,
    upvotes         INTEGER     NOT NULL DEFAULT 0,
    reply_count     INTEGER     NOT NULL DEFAULT 0,
    is_hidden       BOOLEAN     NOT NULL DEFAULT false,
    hidden_at       TIMESTAMPTZ,
    hidden_by       INTEGER,
    hidden_reason   TEXT
);
CREATE INDEX IF NOT EXISTS ix_posts_thread ON social.posts (thread_id, created_at) WHERE parent_id IS NULL;
CREATE INDEX IF NOT EXISTS ix_posts_parent ON social.posts (parent_id, created_at) WHERE parent_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS ix_posts_author ON social.posts (author_id, created_at DESC);

-- Edits never overwrite: each edit is a new signed row. posts.body stays the original text.
CREATE TABLE IF NOT EXISTS social.post_revisions (
    id            BIGSERIAL PRIMARY KEY,
    post_id       BIGINT      NOT NULL REFERENCES social.posts (id),
    revision_no   INTEGER     NOT NULL CHECK (revision_no >= 1),
    author_id     INTEGER     NOT NULL REFERENCES app.users (id),
    body          TEXT        NOT NULL CHECK (char_length(body) BETWEEN 1 AND 4000),
    created_at    TIMESTAMPTZ NOT NULL,
    content_hash  BYTEA       NOT NULL CHECK (octet_length(content_hash) = 32),
    signature     BYTEA       NOT NULL CHECK (octet_length(signature) = 64),
    key_id        TEXT        NOT NULL,
    ledger_seq    BIGINT      NOT NULL UNIQUE REFERENCES social.ledger (seq),
    CONSTRAINT uq_post_revisions UNIQUE (post_id, revision_no)
);

-- Upvotes on takes. value 0 = withdrawn (rows are never deleted).
CREATE TABLE IF NOT EXISTS social.post_votes (
    post_id     BIGINT      NOT NULL REFERENCES social.posts (id),
    user_id     INTEGER     NOT NULL REFERENCES app.users (id),
    value       SMALLINT    NOT NULL CHECK (value IN (0, 1)),
    created_at  TIMESTAMPTZ NOT NULL DEFAULT now(),
    updated_at  TIMESTAMPTZ NOT NULL DEFAULT now(),
    PRIMARY KEY (post_id, user_id)
);

-- ---------------------------------------------------------------------------------------------------
-- Calls: predictions checked against the final score. Locked at kickoff, never edited.
-- ---------------------------------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS social.calls (
    id              BIGSERIAL PRIMARY KEY,
    post_id         BIGINT      NOT NULL UNIQUE REFERENCES social.posts (id),
    author_id       INTEGER     NOT NULL REFERENCES app.users (id),
    fixture_id      INTEGER     NOT NULL,
    template        TEXT        NOT NULL CHECK (template IN ('match_result', 'btts', 'total_goals', 'clean_sheet')),
    params          JSONB       NOT NULL CHECK (jsonb_typeof(params) = 'object'),
    confidence      SMALLINT    NOT NULL CHECK (confidence BETWEEN 50 AND 100),
    locks_at        TIMESTAMPTZ NOT NULL,
    created_at      TIMESTAMPTZ NOT NULL,
    content_hash    BYTEA       NOT NULL CHECK (octet_length(content_hash) = 32),
    signature       BYTEA       NOT NULL CHECK (octet_length(signature) = 64),
    key_id          TEXT        NOT NULL,
    ledger_seq      BIGINT      NOT NULL UNIQUE REFERENCES social.ledger (seq),
    status          TEXT        NOT NULL DEFAULT 'open' CHECK (status IN ('open', 'won', 'lost', 'void')),
    outcome_detail  TEXT,
    resolved_at     TIMESTAMPTZ,
    points          NUMERIC(8, 2),
    agree_count     INTEGER,
    disagree_count  INTEGER,
    CONSTRAINT ck_calls_before_lock CHECK (created_at < locks_at),
    CONSTRAINT ck_calls_resolution CHECK ((status = 'open') = (resolved_at IS NULL)),
    -- An open Call carries no score: points and the vote counts at lock are written only when it's resolved.
    CONSTRAINT ck_calls_open_unscored CHECK (status <> 'open' OR (points IS NULL AND agree_count IS NULL AND disagree_count IS NULL)),
    -- One Call per template per fixture per person: no hedging both sides of the same question.
    CONSTRAINT uq_calls_author_fixture_template UNIQUE (author_id, fixture_id, template)
);
CREATE INDEX IF NOT EXISTS ix_calls_open ON social.calls (locks_at) WHERE status = 'open';
CREATE INDEX IF NOT EXISTS ix_calls_fixture ON social.calls (fixture_id);
CREATE INDEX IF NOT EXISTS ix_calls_author ON social.calls (author_id, resolved_at DESC);

CREATE TABLE IF NOT EXISTS social.call_votes (
    id            BIGSERIAL PRIMARY KEY,
    call_id       BIGINT      NOT NULL REFERENCES social.calls (id),
    user_id       INTEGER     NOT NULL REFERENCES app.users (id),
    side          TEXT        NOT NULL CHECK (side IN ('agree', 'disagree')),
    created_at    TIMESTAMPTZ NOT NULL,
    content_hash  BYTEA       NOT NULL CHECK (octet_length(content_hash) = 32),
    signature     BYTEA       NOT NULL CHECK (octet_length(signature) = 64),
    key_id        TEXT        NOT NULL,
    ledger_seq    BIGINT      NOT NULL UNIQUE REFERENCES social.ledger (seq),
    CONSTRAINT uq_call_votes UNIQUE (call_id, user_id)
);

-- ---------------------------------------------------------------------------------------------------
-- Live match rooms: one public room per fixture, plus private watch-party rooms.
-- ---------------------------------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS social.rooms (
    id             BIGSERIAL PRIMARY KEY,
    fixture_id     INTEGER     NOT NULL,
    kind           TEXT        NOT NULL CHECK (kind IN ('public', 'private')),
    name           TEXT        NOT NULL CHECK (char_length(name) BETWEEN 1 AND 60),
    owner_id       INTEGER REFERENCES app.users (id),
    invite_code    TEXT UNIQUE CHECK (invite_code ~ '^[A-Z2-9]{8}$'),
    created_at     TIMESTAMPTZ NOT NULL DEFAULT now(),
    is_hidden      BOOLEAN     NOT NULL DEFAULT false,
    hidden_at      TIMESTAMPTZ,
    hidden_by      INTEGER,
    hidden_reason  TEXT,
    CONSTRAINT ck_rooms_owner CHECK ((kind = 'private') = (owner_id IS NOT NULL)),
    CONSTRAINT ck_rooms_invite CHECK ((kind = 'private') = (invite_code IS NOT NULL))
);
CREATE UNIQUE INDEX IF NOT EXISTS uq_rooms_public_fixture ON social.rooms (fixture_id) WHERE kind = 'public';
CREATE INDEX IF NOT EXISTS ix_rooms_fixture ON social.rooms (fixture_id);

CREATE TABLE IF NOT EXISTS social.room_members (
    room_id    BIGINT      NOT NULL REFERENCES social.rooms (id),
    user_id    INTEGER     NOT NULL REFERENCES app.users (id),
    joined_at  TIMESTAMPTZ NOT NULL DEFAULT now(),
    PRIMARY KEY (room_id, user_id)
);

CREATE TABLE IF NOT EXISTS social.room_messages (
    id             BIGSERIAL PRIMARY KEY,
    room_id        BIGINT      NOT NULL REFERENCES social.rooms (id),
    author_id      INTEGER     NOT NULL REFERENCES app.users (id),
    body           TEXT        NOT NULL CHECK (char_length(body) BETWEEN 1 AND 500),
    created_at     TIMESTAMPTZ NOT NULL,
    content_hash   BYTEA       NOT NULL CHECK (octet_length(content_hash) = 32),
    signature      BYTEA       NOT NULL CHECK (octet_length(signature) = 64),
    key_id         TEXT        NOT NULL,
    ledger_seq     BIGINT      NOT NULL UNIQUE REFERENCES social.ledger (seq),
    is_hidden      BOOLEAN     NOT NULL DEFAULT false,
    hidden_at      TIMESTAMPTZ,
    hidden_by      INTEGER,
    hidden_reason  TEXT
);
CREATE INDEX IF NOT EXISTS ix_room_messages_room ON social.room_messages (room_id, id DESC);

-- What happened in the match, derived from football.fixtures and football.match_events (written by
-- touchline-sync). source_key makes each item unique, so several API instances announce it once.
CREATE TABLE IF NOT EXISTS social.live_feed (
    id            BIGSERIAL PRIMARY KEY,
    fixture_id    INTEGER     NOT NULL,
    source_key    TEXT        NOT NULL UNIQUE,
    kind          TEXT        NOT NULL,
    minute        SMALLINT,
    extra_minute  SMALLINT,
    team_id       INTEGER,
    text          TEXT        NOT NULL,
    home_score    SMALLINT,
    away_score    SMALLINT,
    created_at    TIMESTAMPTZ NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS ix_live_feed_fixture ON social.live_feed (fixture_id, id);

-- ---------------------------------------------------------------------------------------------------
-- Moderation, reports, checkpoints
-- ---------------------------------------------------------------------------------------------------
-- Granted by an admin in the SQL Editor. app.users.is_admin also counts as a moderator.
CREATE TABLE IF NOT EXISTS social.moderators (
    user_id     INTEGER     PRIMARY KEY REFERENCES app.users (id),
    granted_at  TIMESTAMPTZ NOT NULL DEFAULT now(),
    granted_by  TEXT        NOT NULL
);

CREATE TABLE IF NOT EXISTS social.mod_actions (
    id            BIGSERIAL PRIMARY KEY,
    moderator_id  INTEGER     NOT NULL REFERENCES app.users (id),
    action        TEXT        NOT NULL CHECK (action IN ('hide', 'unhide', 'dismiss_report')),
    target_type   TEXT        NOT NULL CHECK (target_type IN ('thread', 'post', 'room_message', 'room', 'report')),
    target_id     BIGINT      NOT NULL,
    reason        TEXT        NOT NULL CHECK (char_length(reason) BETWEEN 1 AND 500),
    created_at    TIMESTAMPTZ NOT NULL,
    content_hash  BYTEA       NOT NULL CHECK (octet_length(content_hash) = 32),
    signature     BYTEA       NOT NULL CHECK (octet_length(signature) = 64),
    key_id        TEXT        NOT NULL,
    ledger_seq    BIGINT      NOT NULL UNIQUE REFERENCES social.ledger (seq)
);

-- Who reported what is encrypted (AES-256-GCM, by the API). reporter_lookup is a keyed HMAC so the same
-- person can't report one item twice, without storing who they are in the clear.
CREATE TABLE IF NOT EXISTS social.reports (
    id               BIGSERIAL PRIMARY KEY,
    target_type      TEXT        NOT NULL CHECK (target_type IN ('thread', 'post', 'room_message', 'room')),
    target_id        BIGINT      NOT NULL,
    reason           TEXT        NOT NULL CHECK (reason IN ('abuse', 'hate', 'spam', 'misinformation', 'personal_info', 'other')),
    reporter_lookup  BYTEA       NOT NULL CHECK (octet_length(reporter_lookup) = 32),
    reporter_enc     BYTEA       NOT NULL,
    note_enc         BYTEA,
    status           TEXT        NOT NULL DEFAULT 'open' CHECK (status IN ('open', 'actioned', 'dismissed')),
    created_at       TIMESTAMPTZ NOT NULL DEFAULT now(),
    resolved_at      TIMESTAMPTZ,
    resolved_by      INTEGER,
    CONSTRAINT uq_reports_once UNIQUE (target_type, target_id, reporter_lookup)
);
CREATE INDEX IF NOT EXISTS ix_reports_open ON social.reports (created_at) WHERE status = 'open';

-- A signed fingerprint of every chain head at one moment. Published outside the database
-- (docs/integrity.md, "Checkpoints") so history can't be rewritten after the fact.
CREATE TABLE IF NOT EXISTS social.checkpoints (
    id             BIGSERIAL PRIMARY KEY,
    created_at     TIMESTAMPTZ NOT NULL,
    chain_count    INTEGER     NOT NULL,
    last_seq       BIGINT      NOT NULL,
    heads          JSONB       NOT NULL,
    root_hash      BYTEA       NOT NULL CHECK (octet_length(root_hash) = 32),
    signature      BYTEA       NOT NULL CHECK (octet_length(signature) = 64),
    key_id         TEXT        NOT NULL,
    published_ref  TEXT,
    published_at   TIMESTAMPTZ
);

-- ---------------------------------------------------------------------------------------------------
-- Triggers: append-only rules that hold for every role, including a compromised API.
-- ---------------------------------------------------------------------------------------------------
CREATE OR REPLACE FUNCTION social.reject_change() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    RAISE EXCEPTION 'social.%: % is not allowed; social rows are append-only', TG_TABLE_NAME, TG_OP
        USING ERRCODE = '42501';
END $$;

-- A signed row must carry the time it was really written: no backdating, no post-dating.
CREATE OR REPLACE FUNCTION social.require_current_time() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NEW.created_at < clock_timestamp() - interval '2 minutes' OR NEW.created_at > clock_timestamp() + interval '1 minute' THEN
        RAISE EXCEPTION 'social.%: created_at % is not the current time', TG_TABLE_NAME, NEW.created_at
            USING ERRCODE = '22007';
    END IF;
    RETURN NEW;
END $$;

-- Each ledger row must extend its chain's current head (zero hash for a new chain).
CREATE OR REPLACE FUNCTION social.check_ledger_link() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    head BYTEA;
BEGIN
    SELECT entry_hash INTO head FROM social.ledger WHERE chain = NEW.chain ORDER BY seq DESC LIMIT 1;
    IF head IS NULL THEN
        head := decode(repeat('00', 32), 'hex');
    END IF;
    IF NEW.prev_hash <> head THEN
        RAISE EXCEPTION 'social.ledger: prev_hash does not match the head of chain %', NEW.chain
            USING ERRCODE = '23505';
    END IF;
    RETURN NEW;
END $$;

CREATE OR REPLACE FUNCTION social.guard_threads() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF (NEW.id, NEW.kind, NEW.title, NEW.fixture_id, NEW.team_id, NEW.player_id, NEW.created_by, NEW.created_at,
        NEW.content_hash, NEW.signature, NEW.key_id, NEW.ledger_seq)
       IS DISTINCT FROM
       (OLD.id, OLD.kind, OLD.title, OLD.fixture_id, OLD.team_id, OLD.player_id, OLD.created_by, OLD.created_at,
        OLD.content_hash, OLD.signature, OLD.key_id, OLD.ledger_seq) THEN
        RAISE EXCEPTION 'social.threads: a published thread can''t be changed' USING ERRCODE = '42501';
    END IF;
    RETURN NEW;
END $$;

CREATE OR REPLACE FUNCTION social.guard_posts() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF (NEW.id, NEW.thread_id, NEW.parent_id, NEW.author_id, NEW.kind, NEW.body, NEW.created_at,
        NEW.content_hash, NEW.signature, NEW.key_id, NEW.ledger_seq)
       IS DISTINCT FROM
       (OLD.id, OLD.thread_id, OLD.parent_id, OLD.author_id, OLD.kind, OLD.body, OLD.created_at,
        OLD.content_hash, OLD.signature, OLD.key_id, OLD.ledger_seq) THEN
        RAISE EXCEPTION 'social.posts: published text can''t be changed; an edit is a new row in social.post_revisions'
            USING ERRCODE = '42501';
    END IF;
    RETURN NEW;
END $$;

CREATE OR REPLACE FUNCTION social.guard_room_messages() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF (NEW.id, NEW.room_id, NEW.author_id, NEW.body, NEW.created_at, NEW.content_hash, NEW.signature, NEW.key_id, NEW.ledger_seq)
       IS DISTINCT FROM
       (OLD.id, OLD.room_id, OLD.author_id, OLD.body, OLD.created_at, OLD.content_hash, OLD.signature, OLD.key_id, OLD.ledger_seq) THEN
        RAISE EXCEPTION 'social.room_messages: a sent message can''t be changed' USING ERRCODE = '42501';
    END IF;
    RETURN NEW;
END $$;

CREATE OR REPLACE FUNCTION social.guard_rooms() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF (NEW.id, NEW.fixture_id, NEW.kind, NEW.name, NEW.owner_id, NEW.invite_code, NEW.created_at)
       IS DISTINCT FROM
       (OLD.id, OLD.fixture_id, OLD.kind, OLD.name, OLD.owner_id, OLD.invite_code, OLD.created_at) THEN
        RAISE EXCEPTION 'social.rooms: only the hidden flags can change' USING ERRCODE = '42501';
    END IF;
    RETURN NEW;
END $$;

CREATE OR REPLACE FUNCTION social.check_call_insert() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    kickoff TIMESTAMPTZ;
BEGIN
    SELECT starting_at INTO kickoff FROM football.fixtures WHERE id = NEW.fixture_id;
    IF kickoff IS NULL THEN
        RAISE EXCEPTION 'social.calls: fixture % has no kickoff time', NEW.fixture_id USING ERRCODE = '23514';
    END IF;
    IF NEW.locks_at <> kickoff THEN
        RAISE EXCEPTION 'social.calls: locks_at must be the fixture''s kickoff (%)', kickoff USING ERRCODE = '23514';
    END IF;
    IF clock_timestamp() >= kickoff THEN
        RAISE EXCEPTION 'social.calls: fixture % has kicked off; Calls are locked', NEW.fixture_id USING ERRCODE = '23514';
    END IF;
    IF NEW.status <> 'open' OR NEW.resolved_at IS NOT NULL OR NEW.points IS NOT NULL THEN
        RAISE EXCEPTION 'social.calls: a new Call must be open' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END $$;

CREATE OR REPLACE FUNCTION social.guard_calls() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF (NEW.id, NEW.post_id, NEW.author_id, NEW.fixture_id, NEW.template, NEW.params, NEW.confidence, NEW.locks_at,
        NEW.created_at, NEW.content_hash, NEW.signature, NEW.key_id, NEW.ledger_seq)
       IS DISTINCT FROM
       (OLD.id, OLD.post_id, OLD.author_id, OLD.fixture_id, OLD.template, OLD.params, OLD.confidence, OLD.locks_at,
        OLD.created_at, OLD.content_hash, OLD.signature, OLD.key_id, OLD.ledger_seq) THEN
        RAISE EXCEPTION 'social.calls: a Call can''t be edited' USING ERRCODE = '42501';
    END IF;
    IF OLD.status <> 'open' AND
       (NEW.status, NEW.outcome_detail, NEW.resolved_at, NEW.points, NEW.agree_count, NEW.disagree_count)
       IS DISTINCT FROM
       (OLD.status, OLD.outcome_detail, OLD.resolved_at, OLD.points, OLD.agree_count, OLD.disagree_count) THEN
        RAISE EXCEPTION 'social.calls: Call % is already resolved', OLD.id USING ERRCODE = '42501';
    END IF;
    IF NEW.status <> 'open' AND clock_timestamp() < OLD.locks_at THEN
        RAISE EXCEPTION 'social.calls: Call % can''t be resolved before kickoff', OLD.id USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END $$;

CREATE OR REPLACE FUNCTION social.check_call_vote_insert() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    c RECORD;
BEGIN
    SELECT author_id, locks_at, status INTO c FROM social.calls WHERE id = NEW.call_id;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'social.call_votes: Call % does not exist', NEW.call_id USING ERRCODE = '23503';
    END IF;
    IF c.status <> 'open' OR clock_timestamp() >= c.locks_at THEN
        RAISE EXCEPTION 'social.call_votes: Call % is locked', NEW.call_id USING ERRCODE = '23514';
    END IF;
    IF c.author_id = NEW.user_id THEN
        RAISE EXCEPTION 'social.call_votes: you can''t vote on your own Call' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END $$;

DO $$
DECLARE
    t TEXT;
BEGIN
    -- No deletes or truncates on any social table, for any role that doesn't drop the triggers first.
    FOREACH t IN ARRAY ARRAY[
        'ledger', 'threads', 'posts', 'post_revisions', 'post_votes', 'calls', 'call_votes', 'rooms',
        'room_members', 'room_messages', 'live_feed', 'moderators', 'mod_actions', 'reports', 'checkpoints'
    ]
    LOOP
        IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_no_delete' AND tgrelid = format('social.%I', t)::regclass) THEN
            EXECUTE format('CREATE TRIGGER trg_no_delete BEFORE DELETE ON social.%I FOR EACH ROW EXECUTE FUNCTION social.reject_change()', t);
        END IF;
        IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_no_truncate' AND tgrelid = format('social.%I', t)::regclass) THEN
            EXECUTE format('CREATE TRIGGER trg_no_truncate BEFORE TRUNCATE ON social.%I FOR EACH STATEMENT EXECUTE FUNCTION social.reject_change()', t);
        END IF;
    END LOOP;

    -- Rows that never change once written.
    FOREACH t IN ARRAY ARRAY['ledger', 'post_revisions', 'call_votes', 'mod_actions', 'room_members', 'live_feed']
    LOOP
        IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_no_update' AND tgrelid = format('social.%I', t)::regclass) THEN
            EXECUTE format('CREATE TRIGGER trg_no_update BEFORE UPDATE ON social.%I FOR EACH ROW EXECUTE FUNCTION social.reject_change()', t);
        END IF;
    END LOOP;

    -- Signed rows carry the real time they were written.
    FOREACH t IN ARRAY ARRAY['ledger', 'threads', 'posts', 'post_revisions', 'calls', 'call_votes', 'room_messages', 'mod_actions', 'checkpoints']
    LOOP
        IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_current_time' AND tgrelid = format('social.%I', t)::regclass) THEN
            EXECUTE format('CREATE TRIGGER trg_current_time BEFORE INSERT ON social.%I FOR EACH ROW EXECUTE FUNCTION social.require_current_time()', t);
        END IF;
    END LOOP;

    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_ledger_link' AND tgrelid = 'social.ledger'::regclass) THEN
        CREATE TRIGGER trg_ledger_link BEFORE INSERT ON social.ledger FOR EACH ROW EXECUTE FUNCTION social.check_ledger_link();
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_guard' AND tgrelid = 'social.threads'::regclass) THEN
        CREATE TRIGGER trg_guard BEFORE UPDATE ON social.threads FOR EACH ROW EXECUTE FUNCTION social.guard_threads();
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_guard' AND tgrelid = 'social.posts'::regclass) THEN
        CREATE TRIGGER trg_guard BEFORE UPDATE ON social.posts FOR EACH ROW EXECUTE FUNCTION social.guard_posts();
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_guard' AND tgrelid = 'social.room_messages'::regclass) THEN
        CREATE TRIGGER trg_guard BEFORE UPDATE ON social.room_messages FOR EACH ROW EXECUTE FUNCTION social.guard_room_messages();
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_guard' AND tgrelid = 'social.rooms'::regclass) THEN
        CREATE TRIGGER trg_guard BEFORE UPDATE ON social.rooms FOR EACH ROW EXECUTE FUNCTION social.guard_rooms();
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_check_insert' AND tgrelid = 'social.calls'::regclass) THEN
        CREATE TRIGGER trg_check_insert BEFORE INSERT ON social.calls FOR EACH ROW EXECUTE FUNCTION social.check_call_insert();
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_guard' AND tgrelid = 'social.calls'::regclass) THEN
        CREATE TRIGGER trg_guard BEFORE UPDATE ON social.calls FOR EACH ROW EXECUTE FUNCTION social.guard_calls();
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_check_insert' AND tgrelid = 'social.call_votes'::regclass) THEN
        CREATE TRIGGER trg_check_insert BEFORE INSERT ON social.call_votes FOR EACH ROW EXECUTE FUNCTION social.check_call_vote_insert();
    END IF;
END $$;

-- ---------------------------------------------------------------------------------------------------
-- Grants: read football and a few app.users columns; insert and read social; update flags only.
-- ---------------------------------------------------------------------------------------------------
GRANT USAGE ON SCHEMA social TO social_api_user;
GRANT USAGE ON SCHEMA football TO social_api_user;
GRANT USAGE ON SCHEMA app TO social_api_user;

GRANT SELECT ON football.competitions, football.seasons, football.teams, football.players, football.fixtures,
    football.match_events TO social_api_user;

-- Only the columns this service needs: no email, no password hash, no other personal data.
-- Columns from later migrations are granted only if they exist; re-run after those migrations land.
DO $$
DECLARE
    c TEXT;
BEGIN
    FOREACH c IN ARRAY ARRAY['id', 'auth_user_id', 'username', 'is_active', 'is_admin', 'suspended_at', 'deleted_at', 'favourite_club_id']
    LOOP
        IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'app' AND table_name = 'users' AND column_name = c) THEN
            EXECUTE format('GRANT SELECT (%I) ON app.users TO social_api_user', c);
        END IF;
    END LOOP;
END $$;

GRANT SELECT, INSERT ON social.ledger, social.threads, social.posts, social.post_revisions, social.post_votes,
    social.calls, social.call_votes, social.rooms, social.room_members, social.room_messages, social.live_feed,
    social.mod_actions, social.reports, social.checkpoints TO social_api_user;
GRANT SELECT ON social.moderators TO social_api_user;

GRANT UPDATE (post_count, last_post_at, is_hidden, hidden_at, hidden_by, hidden_reason) ON social.threads TO social_api_user;
GRANT UPDATE (revision_count, edited_at, upvotes, reply_count, is_hidden, hidden_at, hidden_by, hidden_reason) ON social.posts TO social_api_user;
GRANT UPDATE (value, updated_at) ON social.post_votes TO social_api_user;
GRANT UPDATE (status, outcome_detail, resolved_at, points, agree_count, disagree_count) ON social.calls TO social_api_user;
GRANT UPDATE (is_hidden, hidden_at, hidden_by, hidden_reason) ON social.rooms TO social_api_user;
GRANT UPDATE (is_hidden, hidden_at, hidden_by, hidden_reason) ON social.room_messages TO social_api_user;
GRANT UPDATE (status, resolved_at, resolved_by) ON social.reports TO social_api_user;
GRANT UPDATE (published_ref, published_at) ON social.checkpoints TO social_api_user;

GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA social TO social_api_user;

-- ---------------------------------------------------------------------------------------------------
-- Row-level security: on for every social table, with one policy for social_api_user (same pattern as
-- touchline-api migration 005). anon/authenticated get nothing if the schema is ever exposed.
-- ---------------------------------------------------------------------------------------------------
DO $$
DECLARE
    t TEXT;
BEGIN
    FOREACH t IN ARRAY ARRAY[
        'ledger', 'threads', 'posts', 'post_revisions', 'post_votes', 'calls', 'call_votes', 'rooms',
        'room_members', 'room_messages', 'live_feed', 'moderators', 'mod_actions', 'reports', 'checkpoints'
    ]
    LOOP
        EXECUTE format('ALTER TABLE social.%I ENABLE ROW LEVEL SECURITY', t);
        IF NOT EXISTS (SELECT 1 FROM pg_policies WHERE schemaname = 'social' AND tablename = t AND policyname = 'social_api_access') THEN
            EXECUTE format('CREATE POLICY social_api_access ON social.%I FOR ALL TO social_api_user USING (true) WITH CHECK (true)', t);
        END IF;
    END LOOP;
END $$;

-- Read policies on the tables this service reads but doesn't own. A policy does nothing while row-level security
-- is off on a table (the case in the Flyway schema today), but tables created through the Supabase SQL Editor
-- have come with RLS switched on and no policies (touchline-api migration 005 / V037). Without these, reads by
-- social_api_user would then silently return no rows. SELECT only; what it can read is still limited by the
-- column grants above.
DO $$
DECLARE
    t TEXT;
BEGIN
    FOREACH t IN ARRAY ARRAY[
        'app.users', 'football.competitions', 'football.seasons', 'football.teams', 'football.players',
        'football.fixtures', 'football.match_events'
    ]
    LOOP
        IF to_regclass(t) IS NOT NULL AND NOT EXISTS (
            SELECT 1 FROM pg_policies WHERE schemaname || '.' || tablename = t AND policyname = 'social_api_read') THEN
            EXECUTE format('CREATE POLICY social_api_read ON %s FOR SELECT TO social_api_user USING (true)', t);
        END IF;
    END LOOP;
END $$;
