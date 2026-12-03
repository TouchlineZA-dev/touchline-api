-- 018 (touchline-sync V054, or the next free version after V052, in order): social module, reveal_reporter moderator action.
-- PENDING: not applied anywhere yet. Phatu applies 017-020 in order as Flyway versions in touchline-sync, by an owner.
-- Moved unchanged from TouchlineZA-dev/social_interactive v0.2.0 (a54dc29) docs/migrations/002_mod_action_reveal_reporter.sql; only these header lines
-- are new. In the original header below, social migration 001 is 017 here, 002 is 018, 003 is 019 and 004 is 020.
--
-- 002: let a moderator's "reveal who filed this report" be recorded as a signed moderator action.
--
-- What:       allows action = 'reveal_reporter' in social.mod_actions (the CHECK in 001 allowed only hide, unhide and
--             dismiss_report).
-- Why:        GET /api/v1/social/mod/reports?reveal=true shows a report's reporter to a moderator. That decryption must
--             itself be logged, as a signed mod action in the "mod" chain (docs/integrity.md, layer 7). Until this
--             migration is applied, the API refuses reveal=true with 503 schema_not_ready and never shows the reporter.
-- Depends on: 001_social_schema.sql.
-- How:        the next Flyway version after 001 in touchline-sync/db/migrations (needs sync team), applied by an owner
--             account. The social API never applies migrations.
-- Re-running: safe. The constraint is replaced only while it doesn't already allow 'reveal_reporter'.

DO $$
DECLARE
    current_def TEXT;
BEGIN
    SELECT pg_get_constraintdef(c.oid) INTO current_def
    FROM pg_constraint c
    WHERE c.conrelid = 'social.mod_actions'::regclass AND c.conname = 'mod_actions_action_check';

    IF current_def IS NULL OR position('reveal_reporter' IN current_def) = 0 THEN
        ALTER TABLE social.mod_actions DROP CONSTRAINT IF EXISTS mod_actions_action_check;
        ALTER TABLE social.mod_actions ADD CONSTRAINT mod_actions_action_check
            CHECK (action IN ('hide', 'unhide', 'dismiss_report', 'reveal_reporter'));
    END IF;
END $$;
