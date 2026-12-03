-- 020 (touchline-sync V056, or the next free version after V052, in order): social module, language terms, link rules and language events (term import runs after this).
-- PENDING: not applied anywhere yet. Phatu applies 017-020 in order as Flyway versions in touchline-sync, by an owner.
-- Moved unchanged from TouchlineZA-dev/social_interactive v0.2.0 (a54dc29) docs/migrations/004_language_terms.sql; only these header lines
-- are new. In the original header below, social migration 001 is 017 here, 002 is 018, 003 is 019 and 004 is 020.
--
-- 004: the language and link policy (sprint 9).
--
-- What:       social.language_terms  the term list imported from the team's term sheet (hate, swear, soften), normalised the
--                                    way the API's WordFilter normalises text. Soften terms carry their replacement.
--             social.link_rules      which link domains and top-level domains are allowed or blocked.
--             social.language_events append-only log of refused writes and cooldowns per user (kind and term id only;
--                                    never the post text), used for the swear cooldown and for moderation statistics.
--             social.mod_actions     + action auto_mute (a system action, no moderator) on target_type user: the 24-hour
--                                    mute after a hate-speech strike, signed in the "mod" chain like other mod actions.
-- Why:        Moderation:BlockedTerms (one list in hosting configuration) is replaced by lists the team curates in a sheet
--             and imports, with different outcomes per list (reject with a strike, reject, or soften).
-- Depends on: 001, 002 and 003.
-- Grants:     social_api_user may SELECT language_terms and link_rules (never write them) and INSERT/SELECT
--             language_events. Only the owner role writes terms and rules: scripts/import-language-terms replaces their
--             contents in one transaction, run by the sync team with the social owner role, never by the API.
-- How:        the next Flyway version after 003 in touchline-sync/db/migrations (needs sync team), applied by an owner
--             account. The social API never applies migrations; until 004 is live nothing is blocked by language or
--             links (the tables don't exist, so the term store is empty) and everything else works as before.
-- Re-running: safe. Tables and constraints are created only if missing, constraints are replaced only when they don't
--             already have the new definition, grants and policies are idempotent.

-- ---------------------------------------------------------------------------------------------------------------
-- Terms and link rules (owner-written, imported)
-- ---------------------------------------------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS social.language_terms (
    id           BIGSERIAL   PRIMARY KEY,
    term         TEXT        NOT NULL CHECK (char_length(term) BETWEEN 1 AND 200),
    list         TEXT        NOT NULL CHECK (list IN ('hate', 'swear', 'soften')),
    replacement  TEXT        CHECK (replacement IS NULL OR char_length(replacement) BETWEEN 1 AND 200),
    category     TEXT        CHECK (category IS NULL OR char_length(category) <= 100),
    language     TEXT        CHECK (language IS NULL OR char_length(language) <= 50),
    imported_at  TIMESTAMPTZ NOT NULL DEFAULT now(),
    CONSTRAINT uq_language_terms_term_list UNIQUE (term, list),
    -- A soften term needs its replacement; the other lists never have one.
    CONSTRAINT ck_language_terms_replacement CHECK ((list = 'soften') = (replacement IS NOT NULL))
);

CREATE TABLE IF NOT EXISTS social.link_rules (
    id           BIGSERIAL   PRIMARY KEY,
    domain       TEXT        NOT NULL CHECK (char_length(domain) BETWEEN 1 AND 253 AND domain = lower(domain)),
    rule         TEXT        NOT NULL CHECK (rule IN ('allow', 'block')),
    match        TEXT        NOT NULL CHECK (match IN ('domain', 'tld', 'ip')),
    category     TEXT        CHECK (category IS NULL OR char_length(category) <= 100),
    imported_at  TIMESTAMPTZ NOT NULL DEFAULT now(),
    CONSTRAINT uq_link_rules_domain_match UNIQUE (domain, match)
);

-- ---------------------------------------------------------------------------------------------------------------
-- Language events (API-written, append-only)
-- ---------------------------------------------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS social.language_events (
    id          BIGSERIAL   PRIMARY KEY,
    user_id     INTEGER     NOT NULL REFERENCES app.users (id),
    kind        TEXT        NOT NULL CHECK (kind IN ('hate', 'swear', 'link_block', 'cooldown')),
    term_id     BIGINT,     -- language_terms.id when a term matched; no foreign key, because the import replaces the terms
    created_at  TIMESTAMPTZ NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS ix_language_events_user_kind_time ON social.language_events (user_id, kind, created_at DESC);

DO $$
DECLARE
    t TEXT;
BEGIN
    -- language_events: never deleted, truncated or changed, and always stamped with the real time (like the audit tables).
    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_no_delete' AND tgrelid = 'social.language_events'::regclass) THEN
        CREATE TRIGGER trg_no_delete BEFORE DELETE ON social.language_events FOR EACH ROW EXECUTE FUNCTION social.reject_change();
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_no_truncate' AND tgrelid = 'social.language_events'::regclass) THEN
        CREATE TRIGGER trg_no_truncate BEFORE TRUNCATE ON social.language_events FOR EACH STATEMENT EXECUTE FUNCTION social.reject_change();
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_no_update' AND tgrelid = 'social.language_events'::regclass) THEN
        CREATE TRIGGER trg_no_update BEFORE UPDATE ON social.language_events FOR EACH ROW EXECUTE FUNCTION social.reject_change();
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'trg_current_time' AND tgrelid = 'social.language_events'::regclass) THEN
        CREATE TRIGGER trg_current_time BEFORE INSERT ON social.language_events FOR EACH ROW EXECUTE FUNCTION social.require_current_time();
    END IF;

    -- Row-level security with the same single policy as every other social table.
    FOREACH t IN ARRAY ARRAY['language_terms', 'link_rules', 'language_events'] LOOP
        EXECUTE format('ALTER TABLE social.%I ENABLE ROW LEVEL SECURITY', t);
        IF NOT EXISTS (SELECT 1 FROM pg_policies WHERE schemaname = 'social' AND tablename = t AND policyname = 'social_api_access') THEN
            EXECUTE format('CREATE POLICY social_api_access ON social.%I FOR ALL TO social_api_user USING (true) WITH CHECK (true)', t);
        END IF;
    END LOOP;
END $$;

-- ---------------------------------------------------------------------------------------------------------------
-- Automatic mutes: a system mod action (no moderator) on a user
-- ---------------------------------------------------------------------------------------------------------------
DO $$
DECLARE
    def TEXT;
BEGIN
    SELECT pg_get_constraintdef(oid) INTO def FROM pg_constraint WHERE conrelid = 'social.mod_actions'::regclass AND conname = 'mod_actions_action_check';
    IF def IS NULL OR position('auto_mute' IN def) = 0 THEN
        ALTER TABLE social.mod_actions DROP CONSTRAINT IF EXISTS mod_actions_action_check;
        ALTER TABLE social.mod_actions ADD CONSTRAINT mod_actions_action_check CHECK (action IN
            ('hide', 'unhide', 'dismiss_report', 'reveal_reporter', 'action_report', 'integrity_hide', 'auto_mute'));
    END IF;

    SELECT pg_get_constraintdef(oid) INTO def FROM pg_constraint WHERE conrelid = 'social.mod_actions'::regclass AND conname = 'mod_actions_target_type_check';
    IF def IS NULL OR position('''user''' IN def) = 0 THEN
        ALTER TABLE social.mod_actions DROP CONSTRAINT IF EXISTS mod_actions_target_type_check;
        ALTER TABLE social.mod_actions ADD CONSTRAINT mod_actions_target_type_check CHECK (target_type IN
            ('thread', 'post', 'room_message', 'room', 'report', 'user'));
    END IF;

    -- System actions (no moderator): the verifier's integrity_hide (003) and the policy's auto_mute, which is always on a user.
    SELECT pg_get_constraintdef(oid) INTO def FROM pg_constraint WHERE conrelid = 'social.mod_actions'::regclass AND conname = 'ck_mod_actions_system';
    IF def IS NULL OR position('auto_mute' IN def) = 0 THEN
        ALTER TABLE social.mod_actions DROP CONSTRAINT IF EXISTS ck_mod_actions_system;
        ALTER TABLE social.mod_actions ADD CONSTRAINT ck_mod_actions_system CHECK (
            (moderator_id IS NULL) = (action IN ('integrity_hide', 'auto_mute'))
            AND (action <> 'auto_mute' OR target_type = 'user'));
    END IF;
END $$;
CREATE INDEX IF NOT EXISTS ix_mod_actions_auto_mute ON social.mod_actions (target_id, created_at DESC) WHERE action = 'auto_mute';

-- ---------------------------------------------------------------------------------------------------------------
-- Grants (idempotent). The API reads terms and rules and appends language events; nothing else.
-- ---------------------------------------------------------------------------------------------------------------
REVOKE ALL ON social.language_terms, social.link_rules, social.language_events FROM social_api_user;
GRANT SELECT ON social.language_terms, social.link_rules TO social_api_user;
GRANT SELECT, INSERT ON social.language_events TO social_api_user;
GRANT USAGE, SELECT ON SEQUENCE social.language_events_id_seq TO social_api_user;
REVOKE ALL ON SEQUENCE social.language_terms_id_seq, social.link_rules_id_seq FROM social_api_user;

COMMENT ON TABLE social.language_terms IS
    'Imported term list (hate, swear, soften), normalised like the API''s WordFilter. Written only by the owner role (scripts/import-language-terms). Never echoed to users.';
COMMENT ON TABLE social.link_rules IS 'Imported link rules (allow/block by domain or top-level domain). Written only by the owner role.';
COMMENT ON TABLE social.language_events IS 'Append-only: refused writes and cooldowns per user (kind and term id only, never the text).';
