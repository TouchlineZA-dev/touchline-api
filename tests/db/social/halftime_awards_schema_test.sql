-- Behaviour tests for docs/migrations/023_social_halftime_awards.sql (match moments, half-time switches and snapshots,
-- Man of the Match and Man of the Weekend). Run against a database with the Touchline schema plus 017-023
-- (SocialSchemaTests.cs runs it, stripping the psql \set and \echo lines). Runs as social_api_user; one transaction,
-- rolled back. Any failed expectation raises.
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

-- A ledger entry written by hand (the API computes real hashes and signatures; tested in C#).
CREATE FUNCTION pg_temp.ledger(chain TEXT, record_type TEXT, record_id BIGINT, content TEXT, prev TEXT, entry TEXT) RETURNS void LANGUAGE sql AS $$
    INSERT INTO social.ledger (chain, record_type, record_id, content_hash, prev_hash, entry_hash, signature, key_id, created_at)
    VALUES (chain, record_type, record_id, decode(repeat(content, 32), 'hex'), decode(repeat(prev, 32), 'hex'), decode(repeat(entry, 32), 'hex'),
            decode(repeat('ff', 64), 'hex'), 'test', clock_timestamp())
$$;

-- Test data, written as the owner.
INSERT INTO football.competitions (id, sportmonks_competition_id, name) VALUES (9201, 992001, 'Awards League');
INSERT INTO football.seasons (id, sportmonks_season_id, competition_id, name, is_current) VALUES (9201, 992001, 9201, '2026/27', false);
INSERT INTO football.teams (id, sportmonks_team_id, name) VALUES (9201, 992001, 'Home FC'), (9202, 992002, 'Away FC');
INSERT INTO football.fixtures (id, sportmonks_fixture_id, competition_id, season_id, home_team_id, away_team_id, starting_at, state_id, home_score, away_score)
VALUES (9201, 992001, 9201, 9201, 9201, 9202, now() + interval '1 day', 1, NULL, NULL),   -- picks first, then half-time
       (9202, 992002, 9201, 9201, 9202, 9201, now() - interval '3 hours', 5, 2, 1);        -- finished
INSERT INTO football.player_lineups (sportmonks_lineup_id, fixture_id, team_id, sportmonks_player_id, player_name, jersey_number, type_id)
VALUES (992001, 9202, 9202, 992001, 'Zz Player', 9, 11);
INSERT INTO app.gameweeks (id, name, start_date, end_date, season_id, number) VALUES (9201, 'Round 1', current_date - 1, current_date, 9201, 1);
INSERT INTO app.fixture_gameweek_assignments (fixture_id, gameweek_id, reason) VALUES (9202, 9201, 'test');
INSERT INTO app.users (id, email, username, auth_user_id) VALUES
    (9201, 'aw1@example.invalid', 'aw_one', gen_random_uuid()),
    (9202, 'aw2@example.invalid', 'aw_two', gen_random_uuid());

SET ROLE social_api_user;

SELECT pg_temp.expect_ok('SELECT sportmonks_player_id, player_name, type_id FROM football.player_lineups LIMIT 1', 'can read football.player_lineups');
SELECT pg_temp.expect_ok('SELECT id, season_id, number FROM app.gameweeks LIMIT 1', 'can read app.gameweeks');
SELECT pg_temp.expect_ok('SELECT fixture_id, gameweek_id FROM app.fixture_gameweek_assignments LIMIT 1', 'can read the fixture to gameweek assignments');
SELECT pg_temp.expect_error($$UPDATE football.player_lineups SET player_name = 'x'$$, '42501', 'cannot write lineups');

-- A pre-match pick, a match thread and a switch post.
SELECT pg_temp.ledger('picks:9201', 'match_pick', 9201, '41', '00', 'c1');
INSERT INTO social.match_picks (id, fixture_id, user_id, pick, created_at, content_hash, signature, key_id, ledger_seq)
VALUES (9201, 9201, 9201, 'home', clock_timestamp(), decode(repeat('41', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
        (SELECT seq FROM social.ledger WHERE record_type = 'match_pick' AND record_id = 9201));
SELECT pg_temp.ledger('threads', 'thread', 9201, '11', '00', 'a1');
INSERT INTO social.threads (id, kind, title, fixture_id, created_at, content_hash, signature, key_id, ledger_seq)
VALUES (9201, 'match', 'Home FC v Away FC', 9201, clock_timestamp(), decode(repeat('11', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
        (SELECT seq FROM social.ledger WHERE record_type = 'thread' AND record_id = 9201));
SELECT pg_temp.ledger('thread:9201', 'post', 9201, '21', '00', 'b1');
SELECT pg_temp.expect_ok($$
    INSERT INTO social.posts (id, thread_id, author_id, kind, body, created_at, content_hash, signature, key_id, ledger_seq)
    VALUES (9201, 9201, 9201, 'switch', 'Switched Home FC → Draw: they look tired', clock_timestamp(), decode(repeat('21', 32), 'hex'),
            decode(repeat('ff', 64), 'hex'), 'test', (SELECT seq FROM social.ledger WHERE record_type = 'post' AND record_id = 9201))
$$, 'a post can be a half-time switch post');

-- ---- Match moments ---------------------------------------------------------------------------------
SELECT pg_temp.expect_error($$INSERT INTO social.match_moments (fixture_id, moment) VALUES (9201, 'halftime')$$, '23514', 'half-time is recorded only at half-time');
SELECT pg_temp.expect_error($$INSERT INTO social.match_moments (fixture_id, moment) VALUES (9201, 'fulltime')$$, '23514', 'full time is recorded only when finished');
RESET ROLE;
UPDATE football.fixtures SET state_id = 3, starting_at = now() - interval '50 minutes', home_score = 1, away_score = 0 WHERE id = 9201;
SET ROLE social_api_user;
SELECT pg_temp.expect_ok($$INSERT INTO social.match_moments (fixture_id, moment) VALUES (9201, 'halftime')$$, 'half-time recorded');
SELECT pg_temp.expect_error($$INSERT INTO social.match_moments (fixture_id, moment) VALUES (9201, 'halftime')$$, '23505', 'once per fixture');
SELECT pg_temp.expect_ok($$INSERT INTO social.match_moments (fixture_id, moment) VALUES (9202, 'fulltime')$$, 'full time recorded');
SELECT pg_temp.expect_error($$INSERT INTO social.match_moments (fixture_id, moment, created_at) VALUES (9202, 'fulltime', now() - interval '1 hour')$$, '22007',
    'a moment carries the current time');
SELECT pg_temp.expect_error($$UPDATE social.match_moments SET created_at = now()$$, '42501', 'moments cannot be changed');

-- ---- Half-time switches ----------------------------------------------------------------------------
SELECT pg_temp.ledger('picks:9201', 'pick_switch', 9201, '61', 'c1', 'c2');
CREATE FUNCTION pg_temp.switch_sql(id BIGINT, uid INTEGER, from_pick TEXT, to_pick TEXT, reason TEXT, content TEXT) RETURNS TEXT LANGUAGE sql AS $$
    SELECT format($f$
        INSERT INTO social.pick_switches (id, fixture_id, user_id, from_pick, to_pick, reason, post_id, created_at, content_hash, signature, key_id, ledger_seq)
        VALUES (%s, 9201, %s, %L, %L, %L, 9201, clock_timestamp(), decode(repeat(%L, 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
                (SELECT seq FROM social.ledger WHERE record_type = 'pick_switch' AND record_id = %s))
    $f$, id, uid, from_pick, to_pick, reason, content, id)
$$;
SELECT pg_temp.expect_error(pg_temp.switch_sql(9201, 9201, 'draw', 'away', 'not my pre-match pick', '61'), '23514', 'a switch starts from the fan''s own latest pick');
SELECT pg_temp.expect_error(pg_temp.switch_sql(9201, 9202, 'home', 'away', 'this fan never picked', '61'), '23514', 'no pre-match pick, no switch');
SELECT pg_temp.expect_error(pg_temp.switch_sql(9201, 9201, 'home', 'home', 'the same pick again', '61'), '23514', 'a switch changes the pick');
SELECT pg_temp.expect_error(pg_temp.switch_sql(9201, 9201, 'home', 'draw', 'too short', '61'), '23514', 'a reason has at least 10 characters');
SELECT pg_temp.expect_ok(pg_temp.switch_sql(9201, 9201, 'home', 'draw', 'they look tired', '61'), 'a fan switches at half-time with a reason');
SELECT pg_temp.ledger('picks:9201', 'pick_switch', 9202, '62', 'c2', 'c3');
SELECT pg_temp.expect_error(pg_temp.switch_sql(9202, 9201, 'home', 'away', 'and once more now', '62'), '23505', 'only one switch per fan per match');
SELECT pg_temp.expect_error($$UPDATE social.pick_switches SET to_pick = 'away'$$, '42501', 'a switch cannot be rewritten');
SELECT pg_temp.expect_error($$DELETE FROM social.pick_switches$$, '42501', 'a switch cannot be deleted');

SELECT pg_temp.ledger('picks:9201', 'halftime_snapshot', 9201, '71', 'c3', 'c4');
SELECT pg_temp.expect_error($$
    INSERT INTO social.halftime_snapshots (id, fixture_id, home_score, away_score, counted_total, switched, detail, taken_at, content_hash, signature, key_id, ledger_seq)
    VALUES (9201, 9201, 1, 0, 1, 2, '{}', clock_timestamp(), decode(repeat('71', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
            (SELECT seq FROM social.ledger WHERE record_type = 'halftime_snapshot' AND record_id = 9201))
$$, '23514', 'switches never exceed counted picks');
SELECT pg_temp.expect_ok($$
    INSERT INTO social.halftime_snapshots (id, fixture_id, home_score, away_score, counted_total, switched, detail, taken_at, content_hash, signature, key_id, ledger_seq)
    VALUES (9201, 9201, 1, 0, 1, 1, '{}', clock_timestamp(), decode(repeat('71', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
            (SELECT seq FROM social.ledger WHERE record_type = 'halftime_snapshot' AND record_id = 9201))
$$, 'the half-time snapshot');
SELECT pg_temp.expect_error($$UPDATE social.halftime_snapshots SET switched = 0$$, '42501', 'a half-time snapshot is frozen');

-- ---- Man of the Match ------------------------------------------------------------------------------
CREATE FUNCTION pg_temp.motm_sql(id BIGINT, fixture INTEGER, content TEXT) RETURNS TEXT LANGUAGE sql AS $$
    SELECT format($f$
        INSERT INTO social.motm_votes (id, fixture_id, user_id, player_id, created_at, content_hash, signature, key_id, ledger_seq)
        VALUES (%s, %s, 9201, 992001, clock_timestamp(), decode(repeat(%L, 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
                (SELECT seq FROM social.ledger WHERE record_type = 'motm_vote' AND record_id = %s))
    $f$, id, fixture, content, id)
$$;
SELECT pg_temp.ledger('awards:9201', 'motm_vote', 9201, '81', '00', 'd1');
SELECT pg_temp.expect_error(pg_temp.motm_sql(9201, 9201, '81'), '23514', 'Man of the Match voting opens at full time');
SELECT pg_temp.ledger('awards:9202', 'motm_vote', 9202, '82', '00', 'd2');
SELECT pg_temp.expect_ok(pg_temp.motm_sql(9202, 9202, '82'), 'a fan votes after full time');
SELECT pg_temp.ledger('awards:9202', 'motm_result', 9201, '83', 'd2', 'd3');
SELECT pg_temp.expect_error($$
    INSERT INTO social.motm_results (id, fixture_id, total_votes, counted_total, detail, closed_at, content_hash, signature, key_id, ledger_seq)
    VALUES (9201, 9202, 1, 1, '{}', now() - interval '1 hour', decode(repeat('83', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
            (SELECT seq FROM social.ledger WHERE record_type = 'motm_result' AND record_id = 9201))
$$, '22007', 'a result closes at the current time');
SELECT pg_temp.expect_ok($$
    INSERT INTO social.motm_results (id, fixture_id, total_votes, counted_total, detail, closed_at, content_hash, signature, key_id, ledger_seq)
    VALUES (9201, 9202, 1, 1, '{}', clock_timestamp(), decode(repeat('83', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
            (SELECT seq FROM social.ledger WHERE record_type = 'motm_result' AND record_id = 9201))
$$, 'the Man of the Match result');
SELECT pg_temp.ledger('awards:9202', 'motm_vote', 9203, '84', 'd3', 'd4');
SELECT pg_temp.expect_error(pg_temp.motm_sql(9203, 9202, '84'), '23514', 'no votes after the result');
SELECT pg_temp.expect_error($$UPDATE social.motm_votes SET player_id = 1$$, '42501', 'votes cannot be changed (a new vote is a new row)');
SELECT pg_temp.expect_error($$DELETE FROM social.motm_results$$, '42501', 'a result cannot be deleted');

-- ---- Man of the Weekend ----------------------------------------------------------------------------
CREATE FUNCTION pg_temp.motw_sql(id BIGINT, content TEXT) RETURNS TEXT LANGUAGE sql AS $$
    SELECT format($f$
        INSERT INTO social.motw_votes (id, gameweek_id, user_id, player_id, created_at, content_hash, signature, key_id, ledger_seq)
        VALUES (%s, 9201, 9201, 992001, clock_timestamp(), decode(repeat(%L, 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
                (SELECT seq FROM social.ledger WHERE record_type = 'motw_vote' AND record_id = %s))
    $f$, id, content, id)
$$;
SELECT pg_temp.ledger('motw:9201', 'motw_vote', 9201, '91', '00', 'e1');
SELECT pg_temp.expect_ok(pg_temp.motw_sql(9201, '91'), 'a fan votes for Man of the Weekend');
SELECT pg_temp.ledger('motw:9201', 'motw_result', 9201, '92', 'e1', 'e2');
SELECT pg_temp.expect_ok($$
    INSERT INTO social.motw_results (id, gameweek_id, total_votes, counted_total, detail, closed_at, content_hash, signature, key_id, ledger_seq)
    VALUES (9201, 9201, 1, 1, '{}', clock_timestamp(), decode(repeat('92', 32), 'hex'), decode(repeat('ff', 64), 'hex'), 'test',
            (SELECT seq FROM social.ledger WHERE record_type = 'motw_result' AND record_id = 9201))
$$, 'the Man of the Weekend result');
SELECT pg_temp.ledger('motw:9201', 'motw_vote', 9202, '93', 'e2', 'e3');
SELECT pg_temp.expect_error(pg_temp.motw_sql(9202, '93'), '23514', 'no Man of the Weekend votes after the result');
SELECT pg_temp.expect_error($$TRUNCATE social.motw_votes$$, '42501', 'votes cannot be truncated');

RESET ROLE;
SELECT pg_temp.expect_error($$DELETE FROM social.pick_switches$$, '42501', 'even the owner cannot delete switches');

ROLLBACK;
\echo 'half-time and awards schema tests passed'
