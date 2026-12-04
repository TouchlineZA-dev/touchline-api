-- A little football data and three fans for trying the social module locally (scripts/social/local-db.sh runs it as the
-- local superuser, playing the part of touchline-sync and touchline-api). Nothing here goes in the social schema:
-- threads, posts, Calls and rooms must be made through the API so they are signed.
-- Times are relative to now, so re-run it (scripts/social/local-db.sh seed) to move the matches back to "now".
-- Ids are fixed (7001...) so the examples in docs/social/local-testing.md work. Rerunnable.

INSERT INTO football.competitions (id, sportmonks_competition_id, name, short_code)
VALUES (7001, 9700001, 'Local Premiership', 'LPR')
ON CONFLICT (id) DO NOTHING;

INSERT INTO football.seasons (id, sportmonks_season_id, competition_id, name, is_current)
VALUES (7001, 9700001, 7001, '2026/2027', true)
ON CONFLICT (id) DO NOTHING;

INSERT INTO football.teams (id, sportmonks_team_id, name, short_code) VALUES
    (7001, 9700001, 'Cape Town Harbour', 'CTH'),
    (7002, 9700002, 'Soweto Lions', 'SOW'),
    (7003, 9700003, 'Durban Tide', 'DUR'),
    (7004, 9700004, 'Pretoria Jacarandas', 'PRE')
ON CONFLICT (id) DO NOTHING;

INSERT INTO football.players (id, sportmonks_player_id, firstname, lastname, display_name, common_name) VALUES
    (7001, 9700001, 'Thabo', 'Nkosi', 'Thabo Nkosi', 'T. Nkosi'),
    (7002, 9700002, 'Liam', 'Petersen', 'Liam Petersen', 'L. Petersen')
ON CONFLICT (id) DO NOTHING;

-- 7001 kicks off in 2 hours (Calls and votes open, public room chat open)
-- 7002 kicked off 30 minutes ago and is live, 1-0, with a goal and a card in the live feed
-- 7003 finished yesterday, 2-1
-- 7004 kicks off tomorrow (Calls open, room chat not open yet)
INSERT INTO football.fixtures (id, sportmonks_fixture_id, competition_id, season_id, home_team_id, away_team_id, starting_at, state_id, home_score, away_score)
VALUES (7001, 9700001, 7001, 7001, 7001, 7002, now() + interval '2 hours', 1, NULL, NULL),
       (7002, 9700002, 7001, 7001, 7003, 7004, now() - interval '30 minutes', 2, 1, 0),
       (7003, 9700003, 7001, 7001, 7002, 7003, now() - interval '1 day', 5, 2, 1),
       (7004, 9700004, 7001, 7001, 7004, 7001, now() + interval '1 day', 1, NULL, NULL)
ON CONFLICT (id) DO UPDATE SET starting_at = EXCLUDED.starting_at, state_id = EXCLUDED.state_id,
    home_score = EXCLUDED.home_score, away_score = EXCLUDED.away_score;

-- Sportmonks event types: 14 goal, 19 yellow card.
INSERT INTO football.match_events (id, sportmonks_event_id, fixture_id, team_id, player_name, type_id, minute, result)
VALUES (7001, 9700001, 7002, 7003, 'Thabo Nkosi', 14, 12, '1-0'),
       (7002, 9700002, 7002, 7004, 'Liam Petersen', 19, 24, NULL)
ON CONFLICT (id) DO UPDATE SET updated_at = now();

-- Fans. auth_user_id is the token "sub" that scripts/social/local-token.sh uses. alice is a moderator (is_admin).
-- (touchline-api creates these rows at sign-in; here we play its part.)
INSERT INTO app.users (id, email, username, auth_user_id, is_admin, favourite_club_id) VALUES
    (7001, 'alice@example.invalid', 'alice', '00000000-0000-4000-8000-00000000a11c', true, 7001),
    (7002, 'bongani@example.invalid', 'bongani', '00000000-0000-4000-8000-0000000b0a61', false, 7002),
    (7003, 'chidi@example.invalid', 'chidi', '00000000-0000-4000-8000-00000000c41d', false, 7003)
ON CONFLICT (id) DO NOTHING;

-- Fan Zone test fans (docs/social/LOCAL_TESTING.md). created_at is reset on every run: the win-prediction split only
-- counts picks from accounts at least 24 hours old, so ModMpho, FanThabo and PickFan01-12 are made 30 days old and
-- NewLerato 1 hour old (re-run the seed to keep her "new" after a day).
INSERT INTO app.users (id, email, username, auth_user_id, is_admin, favourite_club_id, created_at) VALUES
    (7004, 'mpho@example.invalid', 'ModMpho', '00000000-0000-4000-8000-0000000a7001', true, 7001, now() - interval '30 days'),
    (7005, 'thabo@example.invalid', 'FanThabo', '00000000-0000-4000-8000-0000000a7002', false, 7002, now() - interval '30 days'),
    (7006, 'lerato@example.invalid', 'NewLerato', '00000000-0000-4000-8000-0000000a7003', false, 7003, now() - interval '1 hour')
ON CONFLICT (id) DO UPDATE SET created_at = EXCLUDED.created_at;

INSERT INTO app.users (id, email, username, auth_user_id, is_admin, favourite_club_id, created_at)
SELECT 7100 + n, format('pickfan%s@example.invalid', lpad(n::text, 2, '0')), format('PickFan%s', lpad(n::text, 2, '0')),
       format('00000000-0000-4000-8000-0000000a71%s', lpad(n::text, 2, '0'))::uuid, false, 7001 + (n % 4), now() - interval '30 days'
FROM generate_series(1, 12) AS n
ON CONFLICT (id) DO UPDATE SET created_at = EXCLUDED.created_at;
