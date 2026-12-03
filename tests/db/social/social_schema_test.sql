-- Behaviour tests for the social migrations (docs/migrations/017_social_schema.sql to 020). Run against a database that
-- has the Touchline football/app schema plus 017-020 (tests/Touchline.Api.Tests/Db/SocialSchemaTests.cs does this; it
-- strips the psql \set and \echo lines). Moved from social_interactive v0.2.0 tests/db; only this header is new.
-- Runs as social_api_user, the role the social module uses, so grants, row-level security and triggers are all
-- exercised. Everything happens in one transaction that is rolled back. Any failed expectation raises and stops
-- the script with a non-zero exit code.
\set ON_ERROR_STOP on
BEGIN;

-- Helpers (temporary, gone after the session).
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

-- Test data, written as the owner (the sync worker and touchline-api own these rows in production).
INSERT INTO football.competitions (id, sportmonks_competition_id, name) VALUES (9001, 990001, 'Test League');
INSERT INTO football.seasons (id, sportmonks_season_id, competition_id, name, is_current) VALUES (9001, 990001, 9001, '2026/27', true);
INSERT INTO football.teams (id, sportmonks_team_id, name) VALUES (9001, 990001, 'Home FC'), (9002, 990002, 'Away FC');
INSERT INTO football.fixtures (id, sportmonks_fixture_id, competition_id, season_id, home_team_id, away_team_id, starting_at, state_id)
VALUES (9001, 990001, 9001, 9001, 9001, 9002, now() + interval '1 day', 1),   -- upcoming
       (9002, 990002, 9001, 9001, 9002, 9001, now() - interval '1 day', 5),   -- finished
       (9003, 990003, 9001, 9001, 9001, 9002, now() + interval '1 day', 2),   -- kickoff still in the future, but already live (003)
       (9004, 990004, 9001, 9001, 9002, 9001, clock_timestamp() + interval '6 seconds', 1);   -- kicks off during the test (003)
INSERT INTO app.users (id, email, username, auth_user_id) VALUES
    (9001, 'a@example.invalid', 'alice', gen_random_uuid()),
    (9002, 'b@example.invalid', 'bongani', gen_random_uuid()),
    (9003, 'c@example.invalid', 'chidi', gen_random_uuid());

-- Simulate tables created through the Supabase SQL Editor, which come with row-level security switched on.
ALTER TABLE app.users ENABLE ROW LEVEL SECURITY;
ALTER TABLE football.fixtures ENABLE ROW LEVEL SECURITY;

SET ROLE social_api_user;

-- ---- Reads -----------------------------------------------------------------------------------------
SELECT pg_temp.expect_ok('SELECT id, username, auth_user_id FROM app.users LIMIT 1', 'can read the app.users columns it needs');
SELECT pg_temp.expect_error('SELECT email FROM app.users LIMIT 1', '42501', 'cannot read app.users.email');
SELECT pg_temp.expect_error('SELECT password_hash FROM app.users LIMIT 1', '42501', 'cannot read app.users.password_hash');
SELECT pg_temp.expect_ok('SELECT id, starting_at FROM football.fixtures LIMIT 1', 'can read football.fixtures');
SELECT pg_temp.expect_true('SELECT count(*) = 2 FROM app.users WHERE id IN (9001, 9002)', 'sees app.users rows even with row-level security on');
SELECT pg_temp.expect_true('SELECT count(*) = 2 FROM football.fixtures WHERE id IN (9001, 9002)', 'sees fixtures even with row-level security on');
SELECT pg_temp.expect_error($$INSERT INTO app.users (email, username, password_hash) VALUES ('x@example.invalid', 'x', 'x')$$, '42501', 'cannot write app.users');
SELECT pg_temp.expect_error($$UPDATE app.users SET username = 'renamed' WHERE id = 9001$$, '42501', 'cannot rename a user');
SELECT pg_temp.expect_error('UPDATE football.fixtures SET home_score = 9 WHERE id = 9002', '42501', 'cannot write football');

-- ---- Ledger chain ----------------------------------------------------------------------------------
-- Entries are written by hand here; the API computes real hashes and signatures (tested in C#).
SELECT pg_temp.expect_ok($$
    INSERT INTO social.ledger (chain, record_type, record_id, content_hash, prev_hash, entry_hash, signature, key_id, created_at)
    VALUES ('threads', 'thread', 1, decode(repeat('11', 32), 'hex'), decode(repeat('00', 32), 'hex'),
            decode(repeat('a1', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test', clock_timestamp())
$$, 'first entry of a chain starts from the zero hash');

SELECT pg_temp.expect_error($$
    INSERT INTO social.ledger (chain, record_type, record_id, content_hash, prev_hash, entry_hash, signature, key_id, created_at)
    VALUES ('threads', 'thread', 2, decode(repeat('12', 32), 'hex'), decode(repeat('00', 32), 'hex'),
            decode(repeat('a2', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test', clock_timestamp())
$$, '23505', 'a second entry cannot fork from the zero hash');

SELECT pg_temp.expect_error($$
    INSERT INTO social.ledger (chain, record_type, record_id, content_hash, prev_hash, entry_hash, signature, key_id, created_at)
    VALUES ('threads', 'thread', 2, decode(repeat('12', 32), 'hex'), decode(repeat('99', 32), 'hex'),
            decode(repeat('a2', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test', clock_timestamp())
$$, '23505', 'an entry must link to the current head');

SELECT pg_temp.expect_error($$
    INSERT INTO social.ledger (chain, record_type, record_id, content_hash, prev_hash, entry_hash, signature, key_id, created_at)
    VALUES ('thread:1', 'post', 1, decode(repeat('13', 32), 'hex'), decode(repeat('00', 32), 'hex'),
            decode(repeat('a3', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test', clock_timestamp() - interval '1 hour')
$$, '22007', 'ledger entries cannot be backdated');

SELECT pg_temp.expect_error($$UPDATE social.ledger SET key_id = 'x'$$, '42501', 'ledger rows cannot be updated');
SELECT pg_temp.expect_error($$DELETE FROM social.ledger$$, '42501', 'ledger rows cannot be deleted');
SELECT pg_temp.expect_error($$TRUNCATE social.ledger$$, '42501', 'ledger cannot be truncated');

-- ---- Threads and posts -----------------------------------------------------------------------------
SELECT pg_temp.expect_ok($$
    INSERT INTO social.threads (id, kind, title, fixture_id, created_at, content_hash, signature, key_id, ledger_seq)
    VALUES (1, 'match', 'Home FC v Away FC', 9001, clock_timestamp(), decode(repeat('11', 32), 'hex'),
            decode(repeat('ff', 64), 'hex'), 'test', (SELECT seq FROM social.ledger WHERE record_type = 'thread' AND record_id = 1))
$$, 'can insert a match thread');

INSERT INTO social.ledger (chain, record_type, record_id, content_hash, prev_hash, entry_hash, signature, key_id, created_at)
VALUES ('thread:1', 'post', 1, decode(repeat('21', 32), 'hex'), decode(repeat('00', 32), 'hex'),
        decode(repeat('b1', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test', clock_timestamp());

SELECT pg_temp.expect_ok($$
    INSERT INTO social.posts (id, thread_id, author_id, kind, body, created_at, content_hash, signature, key_id, ledger_seq)
    VALUES (1, 1, 9001, 'take', 'Home FC win this easily', clock_timestamp(), decode(repeat('21', 32), 'hex'),
            decode(repeat('ff', 64), 'hex'), 'test', (SELECT seq FROM social.ledger WHERE record_type = 'post' AND record_id = 1))
$$, 'can insert a post');

SELECT pg_temp.expect_error($$UPDATE social.posts SET body = 'I never said that' WHERE id = 1$$, '42501', 'cannot rewrite a post body');
SELECT pg_temp.expect_error($$UPDATE social.posts SET author_id = 9002 WHERE id = 1$$, '42501', 'cannot reassign a post to someone else');
SELECT pg_temp.expect_ok($$UPDATE social.posts SET is_hidden = true, hidden_reason = 'test' WHERE id = 1$$, 'can hide a post (flags only)');
SELECT pg_temp.expect_ok($$UPDATE social.posts SET upvotes = upvotes + 1 WHERE id = 1$$, 'can update counters');
SELECT pg_temp.expect_error($$DELETE FROM social.posts WHERE id = 1$$, '42501', 'cannot delete a post');
SELECT pg_temp.expect_error($$UPDATE social.threads SET title = 'changed' WHERE id = 1$$, '42501', 'cannot rename a thread');

-- ---- Calls -----------------------------------------------------------------------------------------
INSERT INTO social.ledger (chain, record_type, record_id, content_hash, prev_hash, entry_hash, signature, key_id, created_at)
VALUES ('thread:1', 'post', 2, decode(repeat('22', 32), 'hex'), decode(repeat('b1', 32), 'hex'),
        decode(repeat('b2', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test', clock_timestamp()),
       ('thread:1', 'call', 1, decode(repeat('31', 32), 'hex'), decode(repeat('b2', 32), 'hex'),
        decode(repeat('c1', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test', clock_timestamp());
INSERT INTO social.posts (id, thread_id, author_id, kind, body, created_at, content_hash, signature, key_id, ledger_seq)
VALUES (2, 1, 9001, 'call', 'Home FC to win', clock_timestamp(), decode(repeat('22', 32), 'hex'),
        decode(repeat('ff', 64), 'hex'), 'test', (SELECT seq FROM social.ledger WHERE record_type = 'post' AND record_id = 2));

SELECT pg_temp.expect_error($$
    INSERT INTO social.calls (id, post_id, author_id, fixture_id, template, params, confidence, locks_at, created_at,
                              content_hash, signature, key_id, ledger_seq)
    VALUES (1, 2, 9001, 9001, 'match_result', '{"pick":"home"}', 80, now() + interval '2 days', clock_timestamp(),
            decode(repeat('31', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
            (SELECT seq FROM social.ledger WHERE record_type = 'call' AND record_id = 1))
$$, '23514', 'a Call must lock at the real kickoff');

SELECT pg_temp.expect_ok($$
    INSERT INTO social.calls (id, post_id, author_id, fixture_id, template, params, confidence, locks_at, created_at,
                              content_hash, signature, key_id, ledger_seq)
    VALUES (1, 2, 9001, 9001, 'match_result', '{"pick":"home"}', 80,
            (SELECT starting_at FROM football.fixtures WHERE id = 9001), clock_timestamp(),
            decode(repeat('31', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
            (SELECT seq FROM social.ledger WHERE record_type = 'call' AND record_id = 1))
$$, 'can make a Call before kickoff');

SELECT pg_temp.expect_error($$
    INSERT INTO social.calls (id, post_id, author_id, fixture_id, template, params, confidence, locks_at, created_at,
                              content_hash, signature, key_id, ledger_seq)
    VALUES (2, 1, 9002, 9002, 'match_result', '{"pick":"home"}', 80,
            (SELECT starting_at FROM football.fixtures WHERE id = 9002), clock_timestamp(),
            decode(repeat('32', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test', 1)
$$, '23514', 'cannot make a Call after kickoff');

SELECT pg_temp.expect_error($$UPDATE social.calls SET confidence = 100 WHERE id = 1$$, '42501', 'cannot change a Call''s confidence');
SELECT pg_temp.expect_error($$UPDATE social.calls SET params = '{"pick":"away"}' WHERE id = 1$$, '42501', 'cannot change a Call''s pick');
SELECT pg_temp.expect_error($$UPDATE social.calls SET status = 'won', resolved_at = now(), points = 10 WHERE id = 1$$, '23514',
    'cannot resolve a Call before kickoff');
SELECT pg_temp.expect_error($$UPDATE social.calls SET points = 25 WHERE id = 1$$, '23514', 'an open Call cannot carry points');

-- Votes
INSERT INTO social.ledger (chain, record_type, record_id, content_hash, prev_hash, entry_hash, signature, key_id, created_at)
VALUES ('thread:1', 'call_vote', 1, decode(repeat('41', 32), 'hex'), decode(repeat('c1', 32), 'hex'),
        decode(repeat('d1', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test', clock_timestamp());
SELECT pg_temp.expect_error($$
    INSERT INTO social.call_votes (id, call_id, user_id, side, created_at, content_hash, signature, key_id, ledger_seq)
    VALUES (1, 1, 9001, 'agree', clock_timestamp(), decode(repeat('41', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
            (SELECT seq FROM social.ledger WHERE record_type = 'call_vote' AND record_id = 1))
$$, '23514', 'cannot vote on your own Call');
SELECT pg_temp.expect_ok($$
    INSERT INTO social.call_votes (id, call_id, user_id, side, created_at, content_hash, signature, key_id, ledger_seq)
    VALUES (1, 1, 9002, 'disagree', clock_timestamp(), decode(repeat('41', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
            (SELECT seq FROM social.ledger WHERE record_type = 'call_vote' AND record_id = 1))
$$, 'another fan can vote before kickoff');
SELECT pg_temp.expect_error($$UPDATE social.call_votes SET side = 'agree' WHERE id = 1$$, '42501', 'a vote cannot be changed');

-- ---- Rooms -----------------------------------------------------------------------------------------
SELECT pg_temp.expect_ok($$INSERT INTO social.rooms (id, fixture_id, kind, name) VALUES (1, 9001, 'public', 'Home FC v Away FC')$$,
    'can open the public room');
SELECT pg_temp.expect_error($$INSERT INTO social.rooms (fixture_id, kind, name) VALUES (9001, 'public', 'Second')$$, '23505',
    'only one public room per fixture');
SELECT pg_temp.expect_ok($$INSERT INTO social.rooms (id, fixture_id, kind, name, owner_id, invite_code)
    VALUES (2, 9001, 'private', 'Res watch party', 9001, 'ABCD2345')$$, 'can open a private room');
SELECT pg_temp.expect_error($$UPDATE social.rooms SET owner_id = 9002 WHERE id = 2$$, '42501', 'cannot take over a room');

INSERT INTO social.ledger (chain, record_type, record_id, content_hash, prev_hash, entry_hash, signature, key_id, created_at)
VALUES ('room:1', 'room_message', 1, decode(repeat('51', 32), 'hex'), decode(repeat('00', 32), 'hex'),
        decode(repeat('e1', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test', clock_timestamp());
SELECT pg_temp.expect_ok($$
    INSERT INTO social.room_messages (id, room_id, author_id, body, created_at, content_hash, signature, key_id, ledger_seq)
    VALUES (1, 1, 9002, 'That was never a red card', clock_timestamp(), decode(repeat('51', 32), 'hex'),
            decode(repeat('ff', 64), 'hex'), 'test', (SELECT seq FROM social.ledger WHERE record_type = 'room_message' AND record_id = 1))
$$, 'can send a room message');
SELECT pg_temp.expect_error($$UPDATE social.room_messages SET body = 'edited' WHERE id = 1$$, '42501', 'cannot edit a sent message');

SELECT pg_temp.expect_ok($$INSERT INTO social.live_feed (fixture_id, source_key, kind, text) VALUES (9001, 'event:1', 'goal', 'Goal')$$,
    'can record a live feed item');
SELECT pg_temp.expect_error($$INSERT INTO social.live_feed (fixture_id, source_key, kind, text) VALUES (9001, 'event:1', 'goal', 'Goal')$$,
    '23505', 'each live feed item is recorded once');

-- ---- Moderators and reports ------------------------------------------------------------------------
SELECT pg_temp.expect_error($$INSERT INTO social.moderators (user_id, granted_by) VALUES (9002, 'me')$$, '42501',
    'the API cannot make anyone a moderator');
SELECT pg_temp.expect_ok($$
    INSERT INTO social.reports (target_type, target_id, reason, reporter_lookup, reporter_enc)
    VALUES ('post', 1, 'abuse', decode(repeat('61', 32), 'hex'), decode('00', 'hex'))
$$, 'can file a report');
SELECT pg_temp.expect_error($$
    INSERT INTO social.reports (target_type, target_id, reason, reporter_lookup, reporter_enc)
    VALUES ('post', 1, 'spam', decode(repeat('61', 32), 'hex'), decode('00', 'hex'))
$$, '23505', 'the same person cannot report one item twice');
SELECT pg_temp.expect_error($$UPDATE social.reports SET reason = 'other'$$, '42501', 'cannot change a report''s reason');

-- ---- Moderator actions (002 allows reveal_reporter) ---------------------------------------------------
INSERT INTO social.ledger (chain, record_type, record_id, content_hash, prev_hash, entry_hash, signature, key_id, created_at)
VALUES ('mod', 'mod_action', 1, decode(repeat('71', 32), 'hex'), decode(repeat('00', 32), 'hex'),
        decode(repeat('f1', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test', clock_timestamp());
SELECT pg_temp.expect_ok($$
    INSERT INTO social.mod_actions (id, moderator_id, action, target_type, target_id, reason, created_at, content_hash, signature, key_id, ledger_seq)
    VALUES (1, 9001, 'reveal_reporter', 'report', 1, 'review', clock_timestamp(), decode(repeat('71', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
            (SELECT seq FROM social.ledger WHERE record_type = 'mod_action' AND record_id = 1))
$$, 'a reporter reveal can be logged as a mod action (002)');
SELECT pg_temp.expect_error($$
    INSERT INTO social.mod_actions (moderator_id, action, target_type, target_id, reason, created_at, content_hash, signature, key_id, ledger_seq)
    VALUES (9001, 'delete', 'post', 1, 'x', clock_timestamp(), decode(repeat('72', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test', 1)
$$, '23514', 'unknown moderator actions are refused');
SELECT pg_temp.expect_error($$UPDATE social.mod_actions SET reason = 'changed' WHERE id = 1$$, '42501', 'a mod action cannot be changed');

-- ---- 003: hardening ------------------------------------------------------------------------------------
-- M2: a fixture already in play takes no Calls even if its kickoff time is still in the future.
SELECT pg_temp.expect_error($$
    INSERT INTO social.calls (post_id, author_id, fixture_id, template, params, confidence, locks_at, created_at, content_hash, signature, key_id, ledger_seq)
    VALUES (2, 9001, 9003, 'btts', '{"pick":"yes"}', 60, (SELECT starting_at FROM football.fixtures WHERE id = 9003), clock_timestamp(),
            decode(repeat('34', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test', 1)
$$, '23514', 'no Calls on a fixture that has started, whatever its kickoff time says (M2)');

-- L7: a Call's post must be a call post by the same author in the fixture's match thread.
SELECT pg_temp.expect_error($$
    INSERT INTO social.calls (post_id, author_id, fixture_id, template, params, confidence, locks_at, created_at, content_hash, signature, key_id, ledger_seq)
    VALUES (1, 9001, 9001, 'btts', '{"pick":"yes"}', 60, (SELECT starting_at FROM football.fixtures WHERE id = 9001), clock_timestamp(),
            decode(repeat('35', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test', 1)
$$, '23514', 'a Call must sit on its own call post (L7)');

-- M2: the sync brings fixture 9001's kickoff forward and the match starts: votes on its Call are now locked.
RESET ROLE;
UPDATE football.fixtures SET starting_at = now() - interval '5 minutes', state_id = 2 WHERE id = 9001;
SET ROLE social_api_user;
INSERT INTO social.ledger (chain, record_type, record_id, content_hash, prev_hash, entry_hash, signature, key_id, created_at)
VALUES ('thread:1', 'call_vote', 2, decode(repeat('42', 32), 'hex'), decode(repeat('d1', 32), 'hex'),
        decode(repeat('d2', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test', clock_timestamp());
SELECT pg_temp.expect_error($$
    INSERT INTO social.call_votes (id, call_id, user_id, side, created_at, content_hash, signature, key_id, ledger_seq)
    VALUES (2, 1, 9003, 'agree', clock_timestamp(), decode(repeat('42', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
            (SELECT seq FROM social.ledger WHERE record_type = 'call_vote' AND record_id = 2))
$$, '23514', 'votes lock at the fixture''s real kickoff when it is brought forward (M2)');

-- L7: replies and revisions follow the API's rules in the database too.
SELECT pg_temp.expect_error($$
    INSERT INTO social.posts (id, thread_id, parent_id, author_id, kind, body, created_at, content_hash, signature, key_id, ledger_seq)
    VALUES (90, 2, 1, 9002, 'take', 'reply in the wrong thread', clock_timestamp(), decode(repeat('29', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test', 1)
$$, '23514', 'a reply''s parent must be in the same thread (L7)');
SELECT pg_temp.expect_error($$
    INSERT INTO social.post_revisions (post_id, revision_no, author_id, body, created_at, content_hash, signature, key_id, ledger_seq)
    VALUES (1, 1, 9002, 'not my post', clock_timestamp(), decode(repeat('81', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test', 1)
$$, '23514', 'only the author can revise a post (L7)');
SELECT pg_temp.expect_error($$
    INSERT INTO social.post_revisions (post_id, revision_no, author_id, body, created_at, content_hash, signature, key_id, ledger_seq)
    VALUES (2, 1, 9001, 'Away to win', clock_timestamp(), decode(repeat('81', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test', 1)
$$, '23514', 'a Call''s post can never be revised (L7)');
INSERT INTO social.ledger (chain, record_type, record_id, content_hash, prev_hash, entry_hash, signature, key_id, created_at)
VALUES ('thread:1', 'post_revision', 1, decode(repeat('81', 32), 'hex'), decode(repeat('d2', 32), 'hex'),
        decode(repeat('d3', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test', clock_timestamp());
SELECT pg_temp.expect_ok($$
    INSERT INTO social.post_revisions (id, post_id, revision_no, author_id, body, created_at, content_hash, signature, key_id, ledger_seq)
    VALUES (1, 1, 1, 9001, 'Home FC win this comfortably', clock_timestamp(), decode(repeat('81', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
            (SELECT seq FROM social.ledger WHERE record_type = 'post_revision' AND record_id = 1))
$$, 'the author can revise their own take within the window');

-- L7: a row must point at its own ledger entry.
SELECT pg_temp.expect_error($$
    INSERT INTO social.post_revisions (id, post_id, revision_no, author_id, body, created_at, content_hash, signature, key_id, ledger_seq)
    VALUES (2, 1, 1, 9001, 'borrowed entry', clock_timestamp(), decode(repeat('82', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
            (SELECT seq FROM social.ledger WHERE record_type = 'post_revision' AND record_id = 1))
$$, '23514', 'a row cannot borrow another record''s ledger entry (L7)');

-- M3: a match whose kickoff passes during the test, with a Call to resolve.
INSERT INTO social.ledger (chain, record_type, record_id, content_hash, prev_hash, entry_hash, signature, key_id, created_at)
VALUES ('threads', 'thread', 2, decode(repeat('14', 32), 'hex'), decode(repeat('a1', 32), 'hex'),
        decode(repeat('a4', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test', clock_timestamp());
INSERT INTO social.threads (id, kind, title, fixture_id, created_at, content_hash, signature, key_id, ledger_seq)
VALUES (2, 'match', 'Away FC v Home FC', 9004, clock_timestamp(), decode(repeat('14', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
        (SELECT seq FROM social.ledger WHERE record_type = 'thread' AND record_id = 2));
INSERT INTO social.ledger (chain, record_type, record_id, content_hash, prev_hash, entry_hash, signature, key_id, created_at)
VALUES ('thread:2', 'post', 3, decode(repeat('23', 32), 'hex'), decode(repeat('00', 32), 'hex'),
        decode(repeat('b3', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test', clock_timestamp());
INSERT INTO social.ledger (chain, record_type, record_id, content_hash, prev_hash, entry_hash, signature, key_id, created_at)
VALUES ('thread:2', 'call', 2, decode(repeat('32', 32), 'hex'), decode(repeat('b3', 32), 'hex'),
        decode(repeat('c2', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test', clock_timestamp());
INSERT INTO social.posts (id, thread_id, author_id, kind, body, created_at, content_hash, signature, key_id, ledger_seq)
VALUES (3, 2, 9001, 'call', 'Home FC to win', clock_timestamp(), decode(repeat('23', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
        (SELECT seq FROM social.ledger WHERE record_type = 'post' AND record_id = 3));
SELECT pg_temp.expect_ok($$
    INSERT INTO social.calls (id, post_id, author_id, fixture_id, template, params, confidence, locks_at, created_at, content_hash, signature, key_id, ledger_seq)
    VALUES (2, 3, 9001, 9004, 'match_result', '{"pick":"away"}', 50, (SELECT starting_at FROM football.fixtures WHERE id = 9004), clock_timestamp(),
            decode(repeat('32', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test', (SELECT seq FROM social.ledger WHERE record_type = 'call' AND record_id = 2))
$$, 'a Call on its own call post in the match thread is accepted');
SELECT pg_sleep(GREATEST(0, extract(epoch FROM (SELECT starting_at FROM football.fixtures WHERE id = 9004) - clock_timestamp())) + 0.3);

SELECT pg_temp.expect_error($$
    UPDATE social.calls SET status = 'won', resolved_at = now(), points = 999999.00, agree_count = 0, disagree_count = 0, outcome_detail = 'final_score 1-0'
    WHERE id = 2
$$, '23514', 'a Call cannot be resolved with made-up points and no signed resolution (M3)');
SELECT pg_temp.expect_error($$
    UPDATE social.calls SET status = 'lost', resolved_at = now(), points = -5.00, agree_count = 0, disagree_count = 0, outcome_detail = 'final_score 1-0'
    WHERE id = 2
$$, '23514', 'a Call cannot be resolved without its signed resolution record (M3)');
INSERT INTO social.ledger (chain, record_type, record_id, content_hash, prev_hash, entry_hash, signature, key_id, created_at)
VALUES ('thread:2', 'call_resolution', 1, decode(repeat('33', 32), 'hex'), decode(repeat('c2', 32), 'hex'),
        decode(repeat('c3', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test', clock_timestamp());
SELECT pg_temp.expect_error($$
    INSERT INTO social.call_resolutions (id, call_id, status, outcome_detail, agree_count, disagree_count, late_votes, invalid_votes, points, created_at,
                                         content_hash, signature, key_id, ledger_seq)
    VALUES (1, 2, 'lost', 'final_score 1-0', 0, 0, 0, 0, -4.00, clock_timestamp(), decode(repeat('33', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
            (SELECT seq FROM social.ledger WHERE record_type = 'call_resolution' AND record_id = 1))
$$, '23514', 'resolution points must match the Call Score formula (M3)');
SELECT pg_temp.expect_ok($$
    INSERT INTO social.call_resolutions (id, call_id, status, outcome_detail, agree_count, disagree_count, late_votes, invalid_votes, points, created_at,
                                         content_hash, signature, key_id, ledger_seq)
    VALUES (1, 2, 'lost', 'final_score 1-0', 0, 0, 0, 0, -5.00, clock_timestamp(), decode(repeat('33', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
            (SELECT seq FROM social.ledger WHERE record_type = 'call_resolution' AND record_id = 1))
$$, 'a resolution with the formula''s points is accepted');
SELECT pg_temp.expect_error($$
    UPDATE social.calls SET status = 'won', resolved_at = now(), points = 5.00, agree_count = 0, disagree_count = 0, outcome_detail = 'final_score 1-0',
                            resolution_id = 1 WHERE id = 2
$$, '23514', 'the Call must agree with its resolution record (M3)');
SELECT pg_temp.expect_ok($$
    UPDATE social.calls SET status = 'lost', resolved_at = now(), points = -5.00, agree_count = 0, disagree_count = 0, outcome_detail = 'final_score 1-0',
                            resolution_id = 1 WHERE id = 2
$$, 'a Call is resolved together with its signed resolution');
SELECT pg_temp.expect_error($$UPDATE social.call_resolutions SET points = 20 WHERE id = 1$$, '42501', 'a resolution cannot be changed');
SELECT pg_temp.expect_ok($$UPDATE social.calls SET verification_failed_at = now() WHERE id = 1$$, 'an open Call can be flagged as failing verification (M4)');

-- M5: the verifier's state, system moderator actions and failure records.
SELECT pg_temp.expect_ok($$
    INSERT INTO social.chain_verification (chain, verified_seq, verified_hash, checked_at) VALUES ('thread:2', 1, decode(repeat('c3', 32), 'hex'), now())
$$, 'the verifier records how far it got');
SELECT pg_temp.expect_ok($$UPDATE social.chain_verification SET verified_seq = 2 WHERE chain = 'thread:2'$$, 'and moves forward');
SELECT pg_temp.expect_error($$DELETE FROM social.chain_verification$$, '42501', 'verifier state cannot be deleted');
INSERT INTO social.ledger (chain, record_type, record_id, content_hash, prev_hash, entry_hash, signature, key_id, created_at)
VALUES ('mod', 'mod_action', 2, decode(repeat('73', 32), 'hex'), decode(repeat('f1', 32), 'hex'),
        decode(repeat('f2', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test', clock_timestamp());
INSERT INTO social.ledger (chain, record_type, record_id, content_hash, prev_hash, entry_hash, signature, key_id, created_at)
VALUES ('mod', 'mod_action', 3, decode(repeat('74', 32), 'hex'), decode(repeat('f2', 32), 'hex'),
        decode(repeat('f3', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test', clock_timestamp());
SELECT pg_temp.expect_ok($$
    INSERT INTO social.mod_actions (id, moderator_id, action, target_type, target_id, reason, created_at, content_hash, signature, key_id, ledger_seq)
    VALUES (2, NULL, 'integrity_hide', 'post', 1, 'Integrity check failed', clock_timestamp(), decode(repeat('73', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
            (SELECT seq FROM social.ledger WHERE record_type = 'mod_action' AND record_id = 2))
$$, 'the system can record an integrity hide with no moderator (M5)');
SELECT pg_temp.expect_error($$
    INSERT INTO social.mod_actions (id, moderator_id, action, target_type, target_id, reason, created_at, content_hash, signature, key_id, ledger_seq)
    VALUES (3, NULL, 'hide', 'post', 1, 'anonymous hide', clock_timestamp(), decode(repeat('74', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
            (SELECT seq FROM social.ledger WHERE record_type = 'mod_action' AND record_id = 3))
$$, '23514', 'only system integrity hides may have no moderator');
SELECT pg_temp.expect_ok($$
    INSERT INTO social.integrity_failures (seq, chain, record_type, record_id, problem, action_id)
    VALUES ((SELECT seq FROM social.ledger WHERE record_type = 'post' AND record_id = 1), 'thread:1', 'post', 1, 'test', 2)
$$, 'the verifier records a failure');
SELECT pg_temp.expect_error($$UPDATE social.integrity_failures SET problem = 'nothing to see'$$, '42501', 'failure records cannot be changed');
SELECT pg_temp.expect_error($$DELETE FROM social.integrity_failures$$, '42501', 'failure records cannot be deleted');

SELECT pg_temp.expect_ok($$
    INSERT INTO social.checkpoints (created_at, chain_count, last_seq, heads, root_hash, signature, key_id)
    VALUES (clock_timestamp(), 0, 0, '[]', decode(repeat('00', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test')
$$, 'can save a checkpoint');

RESET ROLE;

-- I3: checkpoints and reports keep what they were written with, for the owner too.
SELECT pg_temp.expect_error($$UPDATE social.checkpoints SET root_hash = decode(repeat('11', 32), 'hex')$$, '42501', 'even the owner cannot rewrite a checkpoint (I3)');
SELECT pg_temp.expect_error($$UPDATE social.reports SET reporter_enc = decode('01', 'hex')$$, '42501', 'even the owner cannot rewrite who filed a report (I3)');
-- I1: every function in the social schema has a fixed search_path.
SELECT pg_temp.expect_true($$
    SELECT bool_and(EXISTS (SELECT 1 FROM unnest(p.proconfig) c WHERE c LIKE 'search_path=%'))
    FROM pg_proc p WHERE p.pronamespace = 'social'::regnamespace
$$, 'every social function sets search_path (I1)');


-- ---- The triggers hold for the owner too -----------------------------------------------------------
SELECT pg_temp.expect_error($$UPDATE social.posts SET body = 'rewritten by an admin' WHERE id = 1$$, '42501',
    'even the owner cannot rewrite a post without dropping the trigger');
SELECT pg_temp.expect_error($$DELETE FROM social.room_messages WHERE id = 1$$, '42501', 'even the owner cannot delete a message');
SELECT pg_temp.expect_error($$UPDATE social.calls SET params = '{"pick":"away"}' WHERE id = 1$$, '42501',
    'even the owner cannot change a Call');

-- ---- 004: language terms, link rules, language events and automatic mutes --------------------------
-- Owner (the import): writes terms and rules, which the CHECK constraints keep well-formed. Placeholder words only.
SELECT pg_temp.expect_ok($$
    INSERT INTO social.language_terms (term, list, replacement, category, language) VALUES
        ('zzslurtest', 'hate', NULL, 'slur', 'en'), ('zzsweartest', 'swear', NULL, 'profanity', 'en'), ('zzheck', 'soften', 'zzgosh', 'mild', 'en')
$$, 'the owner can import terms (004)');
SELECT pg_temp.expect_error($$INSERT INTO social.language_terms (term, list) VALUES ('zzother', 'soften')$$, '23514', 'a soften term needs a replacement');
SELECT pg_temp.expect_error($$INSERT INTO social.language_terms (term, list, replacement) VALUES ('zzother', 'hate', 'x')$$, '23514', 'only soften terms have a replacement');
SELECT pg_temp.expect_error($$INSERT INTO social.language_terms (term, list) VALUES ('zzother', 'drop')$$, '23514', 'list is hate, swear or soften');
SELECT pg_temp.expect_error($$INSERT INTO social.language_terms (term, list) VALUES ('zzslurtest', 'hate')$$, '23505', 'a term appears once per list');
SELECT pg_temp.expect_ok($$INSERT INTO social.language_terms (term, list) VALUES ('zzslurtest', 'swear')$$, 'the same term may be on another list');
SELECT pg_temp.expect_ok($$
    INSERT INTO social.link_rules (domain, rule, match, category) VALUES ('example.co.za', 'allow', 'domain', 'news'), ('xxx', 'block', 'tld', 'adult')
$$, 'the owner can import link rules');
SELECT pg_temp.expect_error($$INSERT INTO social.link_rules (domain, rule, match) VALUES ('x.example', 'maybe', 'domain')$$, '23514', 'rule is allow or block');
SELECT pg_temp.expect_error($$INSERT INTO social.link_rules (domain, rule, match) VALUES ('x.example', 'allow', 'path')$$, '23514', 'match is domain, tld or ip');
SELECT pg_temp.expect_error($$INSERT INTO social.link_rules (domain, rule, match) VALUES ('Upper.Example', 'allow', 'domain')$$, '23514', 'domains are stored in lower case');
SELECT pg_temp.expect_ok($$DELETE FROM social.link_rules WHERE domain = 'xxx'$$, 'the owner can replace rules (the import runs in one transaction)');
INSERT INTO social.ledger (chain, record_type, record_id, content_hash, prev_hash, entry_hash, signature, key_id, created_at)
VALUES ('mod', 'mod_action', 4, decode(repeat('75', 32), 'hex'), decode(repeat('f3', 32), 'hex'),
        decode(repeat('f4', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test', clock_timestamp());
-- A ledger entry for the two malformed mutes below, so they reach the CHECK constraints (triggers run first).
INSERT INTO social.ledger (chain, record_type, record_id, content_hash, prev_hash, entry_hash, signature, key_id, created_at)
VALUES ('mod', 'mod_action', 5, decode(repeat('76', 32), 'hex'), decode(repeat('f4', 32), 'hex'),
        decode(repeat('f5', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test', clock_timestamp());

SET ROLE social_api_user;
SELECT pg_temp.expect_true($$SELECT count(*) = 4 FROM social.language_terms$$, 'the API can read the terms');
SELECT pg_temp.expect_true($$SELECT count(*) = 1 FROM social.link_rules$$, 'the API can read the link rules');
SELECT pg_temp.expect_error($$INSERT INTO social.language_terms (term, list) VALUES ('zzapi', 'swear')$$, '42501', 'the API cannot add terms');
SELECT pg_temp.expect_error($$UPDATE social.language_terms SET list = 'soften'$$, '42501', 'the API cannot change terms');
SELECT pg_temp.expect_error($$DELETE FROM social.language_terms$$, '42501', 'the API cannot delete terms');
SELECT pg_temp.expect_error($$INSERT INTO social.link_rules (domain, rule, match) VALUES ('evil.example', 'allow', 'domain')$$, '42501', 'the API cannot add link rules');
SELECT pg_temp.expect_error($$DELETE FROM social.link_rules$$, '42501', 'the API cannot delete link rules');
SELECT pg_temp.expect_ok($$INSERT INTO social.language_events (user_id, kind, term_id) VALUES (9002, 'swear', 2)$$, 'the API records a language event');
SELECT pg_temp.expect_ok($$INSERT INTO social.language_events (user_id, kind) VALUES (9002, 'link_block')$$, 'term_id is optional');
SELECT pg_temp.expect_true($$SELECT count(*) = 2 FROM social.language_events WHERE user_id = 9002$$, 'the API can read language events');
SELECT pg_temp.expect_error($$INSERT INTO social.language_events (user_id, kind) VALUES (9002, 'shout')$$, '23514', 'kind is hate, swear, link_block or cooldown');
SELECT pg_temp.expect_error($$INSERT INTO social.language_events (user_id, kind, created_at) VALUES (9002, 'swear', now() - interval '1 hour')$$, '22007',
    'a language event carries the current time');
SELECT pg_temp.expect_error($$UPDATE social.language_events SET kind = 'hate'$$, '42501', 'language events cannot be changed');
SELECT pg_temp.expect_error($$DELETE FROM social.language_events$$, '42501', 'language events cannot be deleted');
SELECT pg_temp.expect_error($$TRUNCATE social.language_events$$, '42501', 'language events cannot be truncated');
SELECT pg_temp.expect_true($$
    SELECT NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'social' AND table_name = 'language_events'
                       AND column_name IN ('body', 'text', 'content', 'term'))
$$, 'language events store no post text and no term');
SELECT pg_temp.expect_ok($$
    INSERT INTO social.mod_actions (id, moderator_id, action, target_type, target_id, reason, created_at, content_hash, signature, key_id, ledger_seq)
    VALUES (4, NULL, 'auto_mute', 'user', 9002, 'Automatic 24-hour mute: blocked content', clock_timestamp(), decode(repeat('75', 32), 'hex'),
            decode(repeat('ff', 64), 'hex'), 'test', (SELECT seq FROM social.ledger WHERE record_type = 'mod_action' AND record_id = 4))
$$, 'the system records an automatic mute on a user (004)');
SELECT pg_temp.expect_error($$
    INSERT INTO social.mod_actions (id, moderator_id, action, target_type, target_id, reason, created_at, content_hash, signature, key_id, ledger_seq)
    VALUES (5, NULL, 'auto_mute', 'post', 1, 'wrong target', clock_timestamp(), decode(repeat('76', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
            (SELECT seq FROM social.ledger WHERE record_type = 'mod_action' AND record_id = 5))
$$, '23514', 'an automatic mute is always on a user');
SELECT pg_temp.expect_error($$
    INSERT INTO social.mod_actions (id, moderator_id, action, target_type, target_id, reason, created_at, content_hash, signature, key_id, ledger_seq)
    VALUES (5, 9001, 'auto_mute', 'user', 9002, 'by a person', clock_timestamp(), decode(repeat('76', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
            (SELECT seq FROM social.ledger WHERE record_type = 'mod_action' AND record_id = 5))
$$, '23514', 'an automatic mute has no moderator');
SELECT pg_temp.expect_error($$UPDATE social.mod_actions SET reason = 'changed' WHERE id = 4$$, '42501', 'an automatic mute cannot be changed');
RESET ROLE;
SELECT pg_temp.expect_error($$DELETE FROM social.language_events$$, '42501', 'even the owner cannot delete language events');

ROLLBACK;
\echo 'social schema tests passed'
