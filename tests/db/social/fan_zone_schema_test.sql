-- Behaviour tests for docs/migrations/022_social_fan_zone.sql (author removals, blocks, reply markers, match picks and
-- kickoff snapshots). Run against a database with the Touchline schema plus 017-022 (SocialSchemaTests.cs runs it, stripping
-- the psql \set and \echo lines). Runs as social_api_user so grants, row-level security and triggers are exercised; one
-- transaction, rolled back. Any failed expectation raises.
\set ON_ERROR_STOP on
BEGIN;

CREATE FUNCTION pg_temp.expect_error(stmt TEXT, expected_state TEXT, label TEXT) RETURNS void LANGUAGE plpgsql AS $$
BEGIN
    BEGIN
        EXECUTE stmt;
    EXCEPTION WHEN OTHERS THEN
        IF SQLSTATE = expected_state THEN
            RAISE NOTICE 'ok   %', label;
            RETURN;
        END IF;
        RAISE EXCEPTION 'FAIL % : expected SQLSTATE % but got % (%)', label, expected_state, SQLSTATE, SQLERRM;
    END;
    RAISE EXCEPTION 'FAIL % : statement succeeded but should have failed: %', label, stmt;
END $$;

CREATE FUNCTION pg_temp.expect_true(query TEXT, label TEXT) RETURNS void LANGUAGE plpgsql AS $$
DECLARE
    result BOOLEAN;
BEGIN
    EXECUTE query INTO result;
    IF result IS DISTINCT FROM true THEN
        RAISE EXCEPTION 'FAIL % : expected true from: %', label, query;
    END IF;
    RAISE NOTICE 'ok   %', label;
END $$;

CREATE FUNCTION pg_temp.expect_ok(stmt TEXT, label TEXT) RETURNS void LANGUAGE plpgsql AS $$
BEGIN
    EXECUTE stmt;
    RAISE NOTICE 'ok   %', label;
EXCEPTION WHEN OTHERS THEN
    RAISE EXCEPTION 'FAIL % : % (%)', label, SQLERRM, SQLSTATE;
END $$;

-- Test data, written as the owner.
INSERT INTO football.competitions (id, sportmonks_competition_id, name) VALUES (9101, 991001, 'Fan Zone League');
INSERT INTO football.seasons (id, sportmonks_season_id, competition_id, name, is_current) VALUES (9101, 991001, 9101, '2026/27', false);
INSERT INTO football.teams (id, sportmonks_team_id, name) VALUES (9101, 991001, 'Home FC'), (9102, 991002, 'Away FC');
INSERT INTO football.fixtures (id, sportmonks_fixture_id, competition_id, season_id, home_team_id, away_team_id, starting_at, state_id)
VALUES (9101, 991001, 9101, 9101, 9101, 9102, now() + interval '1 day', 1),   -- upcoming
       (9102, 991002, 9101, 9101, 9102, 9101, now() - interval '1 hour', 2);  -- kicked off
INSERT INTO app.users (id, email, username, auth_user_id) VALUES
    (9101, 'fz1@example.invalid', 'fz_author', gen_random_uuid()),
    (9102, 'fz2@example.invalid', 'fz_other', gen_random_uuid());

SET ROLE social_api_user;

SELECT pg_temp.expect_ok('SELECT id, created_at FROM app.users LIMIT 1', 'can read app.users.created_at (the new-account guard)');

-- ---- Author removals -------------------------------------------------------------------------------
INSERT INTO social.ledger (chain, record_type, record_id, content_hash, prev_hash, entry_hash, signature, key_id, created_at)
VALUES ('threads', 'thread', 9101, decode(repeat('11', 32), 'hex'), decode(repeat('00', 32), 'hex'), decode(repeat('a1', 32), 'hex'),
        decode(repeat('ff', 64), 'hex'), 'test', clock_timestamp());
INSERT INTO social.threads (id, kind, title, fixture_id, created_at, content_hash, signature, key_id, ledger_seq)
VALUES (9101, 'match', 'Home FC v Away FC', 9101, clock_timestamp(), decode(repeat('11', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
        (SELECT seq FROM social.ledger WHERE record_type = 'thread' AND record_id = 9101));
INSERT INTO social.ledger (chain, record_type, record_id, content_hash, prev_hash, entry_hash, signature, key_id, created_at)
VALUES ('thread:9101', 'post', 9101, decode(repeat('21', 32), 'hex'), decode(repeat('00', 32), 'hex'), decode(repeat('b1', 32), 'hex'),
        decode(repeat('ff', 64), 'hex'), 'test', clock_timestamp());
INSERT INTO social.posts (id, thread_id, author_id, kind, body, created_at, content_hash, signature, key_id, ledger_seq)
VALUES (9101, 9101, 9101, 'take', 'A take to remove', clock_timestamp(), decode(repeat('21', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
        (SELECT seq FROM social.ledger WHERE record_type = 'post' AND record_id = 9101));
INSERT INTO social.ledger (chain, record_type, record_id, content_hash, prev_hash, entry_hash, signature, key_id, created_at)
VALUES ('thread:9101', 'author_remove', 9101, decode(repeat('31', 32), 'hex'), decode(repeat('b1', 32), 'hex'), decode(repeat('b2', 32), 'hex'),
        decode(repeat('ff', 64), 'hex'), 'test', clock_timestamp());

SELECT pg_temp.expect_error($$
    INSERT INTO social.author_removals (id, target_type, target_id, author_id, created_at, content_hash, signature, key_id, ledger_seq)
    VALUES (9101, 'post', 9101, 9102, clock_timestamp(), decode(repeat('31', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
            (SELECT seq FROM social.ledger WHERE record_type = 'author_remove' AND record_id = 9101))
$$, '42501', 'only the author can remove a post');
SELECT pg_temp.expect_error($$
    INSERT INTO social.author_removals (id, target_type, target_id, author_id, created_at, content_hash, signature, key_id, ledger_seq)
    VALUES (9101, 'post', 99999999, 9101, clock_timestamp(), decode(repeat('31', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
            (SELECT seq FROM social.ledger WHERE record_type = 'author_remove' AND record_id = 9101))
$$, '23503', 'a removal needs a real post');
SELECT pg_temp.expect_ok($$
    INSERT INTO social.author_removals (id, target_type, target_id, author_id, created_at, content_hash, signature, key_id, ledger_seq)
    VALUES (9101, 'post', 9101, 9101, clock_timestamp(), decode(repeat('31', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
            (SELECT seq FROM social.ledger WHERE record_type = 'author_remove' AND record_id = 9101))
$$, 'the author removes their take (a signed record)');
SELECT pg_temp.expect_true($$SELECT body = 'A take to remove' FROM social.posts WHERE id = 9101$$, 'the post row is untouched');
SELECT pg_temp.expect_error($$UPDATE social.author_removals SET author_id = 9102$$, '42501', 'removals cannot be changed');
SELECT pg_temp.expect_error($$DELETE FROM social.author_removals$$, '42501', 'removals cannot be deleted (no undo by deletion)');
SELECT pg_temp.expect_error($$TRUNCATE social.author_removals$$, '42501', 'removals cannot be truncated');

-- ---- Blocks ----------------------------------------------------------------------------------------
SELECT pg_temp.expect_error($$INSERT INTO social.blocks (blocker_id, blocked_id, action) VALUES (9101, 9101, 'block')$$, '23514', 'nobody blocks themselves');
SELECT pg_temp.expect_error($$INSERT INTO social.blocks (blocker_id, blocked_id, action) VALUES (9101, 9102, 'mute')$$, '23514', 'action is block or unblock');
SELECT pg_temp.expect_ok($$INSERT INTO social.blocks (blocker_id, blocked_id, action) VALUES (9101, 9102, 'block')$$, 'a fan blocks another');
SELECT pg_temp.expect_true($$SELECT count(*) = 1 FROM social.blocks_current WHERE blocker_id = 9101 AND blocked_id = 9102$$, 'the block is current');
SELECT pg_temp.expect_ok($$INSERT INTO social.blocks (blocker_id, blocked_id, action) VALUES (9101, 9102, 'unblock')$$, 'and unblocks');
SELECT pg_temp.expect_true($$SELECT count(*) = 0 FROM social.blocks_current WHERE blocker_id = 9101$$, 'the latest event counts');
SELECT pg_temp.expect_error($$UPDATE social.blocks SET action = 'block'$$, '42501', 'block events cannot be changed');
SELECT pg_temp.expect_error($$DELETE FROM social.blocks$$, '42501', 'block events cannot be deleted');

-- ---- Reply markers ---------------------------------------------------------------------------------
SELECT pg_temp.expect_ok($$INSERT INTO social.reply_seen (user_id, seen_post_id) VALUES (9101, 9101)$$, 'a fan marks replies as seen');
SELECT pg_temp.expect_error($$UPDATE social.reply_seen SET seen_post_id = 1$$, '42501', 'seen markers cannot be changed');

-- ---- Match picks -----------------------------------------------------------------------------------
INSERT INTO social.ledger (chain, record_type, record_id, content_hash, prev_hash, entry_hash, signature, key_id, created_at)
VALUES ('picks:9101', 'match_pick', 9101, decode(repeat('41', 32), 'hex'), decode(repeat('00', 32), 'hex'), decode(repeat('c1', 32), 'hex'),
        decode(repeat('ff', 64), 'hex'), 'test', clock_timestamp()),
       ('picks:9102', 'match_pick', 9102, decode(repeat('42', 32), 'hex'), decode(repeat('00', 32), 'hex'), decode(repeat('c2', 32), 'hex'),
        decode(repeat('ff', 64), 'hex'), 'test', clock_timestamp());
SELECT pg_temp.expect_ok($$
    INSERT INTO social.match_picks (id, fixture_id, user_id, pick, created_at, content_hash, signature, key_id, ledger_seq)
    VALUES (9101, 9101, 9101, 'home', clock_timestamp(), decode(repeat('41', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
            (SELECT seq FROM social.ledger WHERE record_type = 'match_pick' AND record_id = 9101))
$$, 'a fan picks before kickoff');
SELECT pg_temp.expect_error($$
    INSERT INTO social.match_picks (id, fixture_id, user_id, pick, created_at, content_hash, signature, key_id, ledger_seq)
    VALUES (9102, 9102, 9101, 'home', clock_timestamp(), decode(repeat('42', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
            (SELECT seq FROM social.ledger WHERE record_type = 'match_pick' AND record_id = 9102))
$$, '23514', 'picks lock at kickoff');
SELECT pg_temp.expect_error($$UPDATE social.match_picks SET pick = 'away'$$, '42501', 'a pick cannot be rewritten (a new pick is a new row)');
SELECT pg_temp.expect_error($$DELETE FROM social.match_picks$$, '42501', 'picks cannot be deleted');

-- ---- Kickoff snapshots -----------------------------------------------------------------------------
INSERT INTO social.ledger (chain, record_type, record_id, content_hash, prev_hash, entry_hash, signature, key_id, created_at)
VALUES ('picks:9101', 'pick_snapshot', 9101, decode(repeat('51', 32), 'hex'), decode(repeat('c1', 32), 'hex'), decode(repeat('d1', 32), 'hex'),
        decode(repeat('ff', 64), 'hex'), 'test', clock_timestamp()),
       ('picks:9102', 'pick_snapshot', 9102, decode(repeat('52', 32), 'hex'), decode(repeat('c2', 32), 'hex'), decode(repeat('d2', 32), 'hex'),
        decode(repeat('ff', 64), 'hex'), 'test', clock_timestamp());
SELECT pg_temp.expect_error($$
    INSERT INTO social.pick_snapshots (id, fixture_id, home, draw, away, total, counted_total, sources, taken_at, content_hash, signature, key_id, ledger_seq)
    VALUES (9101, 9101, 1, 0, 0, 1, 1, '{}', clock_timestamp(), decode(repeat('51', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
            (SELECT seq FROM social.ledger WHERE record_type = 'pick_snapshot' AND record_id = 9101))
$$, '23514', 'no snapshot before kickoff');
SELECT pg_temp.expect_error($$
    INSERT INTO social.pick_snapshots (id, fixture_id, home, draw, away, total, counted_total, sources, taken_at, content_hash, signature, key_id, ledger_seq)
    VALUES (9102, 9102, 2, 0, 0, 1, 1, '{}', clock_timestamp(), decode(repeat('52', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
            (SELECT seq FROM social.ledger WHERE record_type = 'pick_snapshot' AND record_id = 9102))
$$, '23514', 'snapshot counts add up');
SELECT pg_temp.expect_ok($$
    INSERT INTO social.pick_snapshots (id, fixture_id, home, draw, away, total, counted_total, sources, taken_at, content_hash, signature, key_id, ledger_seq)
    VALUES (9102, 9102, 0, 0, 0, 0, 0, '{"stats":"0.4000/0.3000/0.3000"}', clock_timestamp(), decode(repeat('52', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
            (SELECT seq FROM social.ledger WHERE record_type = 'pick_snapshot' AND record_id = 9102))
$$, 'a snapshot after kickoff');
SELECT pg_temp.expect_error($$UPDATE social.pick_snapshots SET home = 5$$, '42501', 'a snapshot is frozen');
SELECT pg_temp.expect_error($$DELETE FROM social.pick_snapshots$$, '42501', 'a snapshot cannot be deleted');

RESET ROLE;
SELECT pg_temp.expect_error($$DELETE FROM social.author_removals$$, '42501', 'even the owner cannot delete removals');

ROLLBACK;
\echo 'fan zone schema tests passed'
