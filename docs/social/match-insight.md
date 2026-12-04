# Match Insight

Match Insight sits on every match page, next to the discussion; migration 023 adds the half-time switch, Touchline Man of the Match and Man of the Weekend, and a match stats panel (below). It shows what Touchline fans think will happen, plus
plain football facts: head to head, recent form and how much fans are talking about the match. It's part of the social
module, so it's off unless `Social__Enabled=true`, and it needs migration 022 (until then its routes answer 503
`schema_not_ready`). Routes are in [endpoints.md](endpoints.md#match-insight-022).

## Football stats and fan opinion

Match Insight presents **football stats and fan opinion**, nothing else.

- It never shows odds, probabilities, prices or payouts, and it never says "odds", "probability", "bet" or "tips".
  Percentages are "X% of fans picked …", "top predictors lean …" or "a simple stats estimate".
- No bookmaker names, logos or links anywhere: not in the API, the apps or these docs.
- Every stats area carries the line **"Stats are for information only. Past results don't guarantee future results."**
- No AI or machine learning, and no outside AI services. Post and reasoning text is only ever **counted** (posts in the
  match thread for "buzz"), never read or analysed.

## Win picks

A signed-in fan picks **home, draw or away** (`PUT /fixtures/{id}/pick`). Each pick is a signed `match_pick` record in
the fixture's own chain (`picks:{fixtureId}`). A fan can change it as often as they like **until kickoff**; the latest pick
counts, and every earlier one stays in the ledger (nothing is rewritten). Picks carry no text, so a muted fan can still
pick. 10 picks a minute per fan.

The split is shown only when it means something:

- **At least 10 counted picks.** Below that the app shows "Not enough picks yet" (`notEnoughPicks: true`, no percentages).
- **Before kickoff, only to fans who have picked themselves**, so nobody just copies the crowd. Everyone else sees how many
  fans have picked, not which way.
- **After kickoff, to everyone**, from the frozen snapshot (below).

Percentages are whole numbers that always add up to 100 (largest remainders get the rounding).

### The fake-account guard

A pick counts publicly only if the account was at least `Social__PickMinAccountAgeHours` old (default 24) **when the pick
was made**. Newer accounts can pick, and see their own pick, but they're in `total`, not `countedTotal`. That stops a batch
of fresh accounts from swinging the split. A pick whose signed record fails verification is left out entirely.

## Top predictors

Every visible **match result Call** on the fixture counts towards "Top predictors lean <team> · N Calls", weighted by the
caller's tier this season (the same record and ladder as the leaderboard): Rookie 1, Starter 2, Captain 3, Oracle 4.
`callCount` is the number of Calls; the percentages are the weighted split.

## Head to head, form and buzz

- **Head to head:** the last 5 decided meetings (either venue), newest first, with W/D/L for the home team and the totals.
- **Form:** each team's last 5 decided results, newest first.
- **Decided** means what it means for Calls: a full-time result (state 5) with both scores. Extra time, penalties, awarded
  and walk-over results and matches never played are void and skipped; matches still in play are skipped.
- **Buzz:** posts in the match thread, Calls on the match, and distinct fans who posted, called or picked. Counts only.
- **Stats estimate:** a simple, explainable rule of thumb from form (points per game), head to head and home advantage
  (`StatsEstimate` in `src/Touchline.Social.Core/Insight/Insight.cs`). It's not a trained model and it's shown as one
  source among others.

## The kickoff snapshot

At kickoff the picks and every prediction source are frozen into a signed **`pick_snapshot`** record: the counted split,
the totals and each source's shares (`fans`, `callers`, `stats`, and any source added later). A background pass
(`PickSnapshotWorker`, every 60 seconds) takes it for fixtures that kicked off in the last 3 days; reading a match's
insight after kickoff takes it too if the pass hasn't yet. There is one snapshot per fixture (the database enforces it),
and it can never be changed.

**After kickoff, only the snapshot is served** (`fromSnapshot: true`, `snapshotAt`, `snapshotId`). Anyone can verify it at
`GET /integrity/records/pick_snapshot/{snapshotId}`. After full time the insight adds the result and "X% of fans called
it" (counted picks that matched the result; not shown for void matches or with fewer than 10 counted picks).

## How accurate are fans?

`GET /insight/track-record?season=&competitionId=` scores every prediction source over decided matches that have a
snapshot. Void matches are left out.

- **Matches** and **hit rate**: how often the side the source leaned to happened.
- **Brier score** (3 outcomes): the sum over home, draw and away of (share − happened)², averaged over matches. 0 is
  perfect, 2 is as wrong as possible; guessing a third each scores 0.667.
- **Calibration**: every share is put in one of ten buckets (0–0.1, …, 0.9–1.0); each bucket shows the average share and how
  often that outcome actually happened. A well-calibrated source's 60% outcomes happen about 60% of the time.

The apps hide the "How accurate are fans?" link until at least 20 matches are resolved.

## Prediction sources

Every source implements `IPredictionSource` (`src/Touchline.Api/Social/Services/Insight/PredictionSources.cs`): a name, a
label and the home/draw/away shares it gives a fixture (or none). The snapshot asks every registered source; the track
record scores every source. Adding a source is one class and one DI registration in `SocialModule.cs`, and a broken source
never blocks a snapshot (it's just missing from it). The current sources are fan picks (`fans`), top predictors
(`callers`) and the stats estimate (`stats`). There is no model behind any of them.

## Half-time switch

At half-time (state 3) fans who picked before kickoff can switch, **once**, to a different pick, with a reason of 10–280
characters (`PUT /fixtures/{id}/pick/halftime`). The reason is text, so the language and link policy applies and muted fans
can't switch. A switch is a signed `pick_switch` record, and it posts "Switched Pirates → Chiefs: <reason>" into the match
thread as a `switch` post that fans can upvote (it can't be edited or removed).

- **The window** opens when the API first sees the fixture at half-time (`social.match_moments`) and closes when the second
  half starts or `Social__HalftimeWindowMinutes` (25) later, whichever is first.
- **Counting:** a switch counts when the fan's pre-match pick counted (the same account-age guard).
- **The insight's `halftime`:** the half-time score, the goals and red cards so far (minute, team, player, from match
  events), the counted split before and after, how many fans switched (and the %), the flows (home → draw and so on) and the
  three most upvoted switch reasons.
- **The snapshot:** when the window closes, all of that is frozen into a signed `halftime_snapshot`, served from then on.
- **After full time:** "Switchers right X% · Stickers right Y%": of the counted fans who switched, how many ended on the
  right pick; of those who stuck, how many were right all along.
- **Track record:** the split after switching is scored as one more source, `halftimeFans`.

## Touchline Man of the Match and Man of the Weekend

- **Man of the Match** opens at full time (5, 7 or 8) and closes `Social__MotmHours` (24) later. The candidates are the
  players who played: the starting XI plus substitutes who came on (from substitution events). Without lineups there's no
  vote (`motm_unavailable`). Each player shows a stat line from match events: goals, assists (where goal events name one)
  and cards. Fans vote (signed `motm_vote`, changeable until it closes, the latest counts, the account-age guard applies);
  the percentages show after you vote or once it closes. The result (signed `motm_result`) has the winner(s), a tie shared,
  and the top 3.
- **Man of the Weekend** is per gameweek: the candidates are that round's Man of the Match winners. It opens when every
  fixture in the round has a closed result, or `Social__MotwMaxWaitHours` (72) after the round's last full time, and closes
  `Social__MotwHours` (48) later. Votes and the result follow the Man of the Match pattern (`motw_vote`, `motw_result`).
- **Hall of fame:** `GET /awards?season=` lists every winner and counts per player.

## Match stats panel

`GET /fixtures/{id}/stats?last=10` gives plain football stats for each team over its last N finished matches (all venues)
and at this venue only (home for the home team, away for the away team), plus their head-to-head meetings: matches used,
average goals for and against, both teams scoring %, over 1.5 / 2.5 / 3.5 goals %, clean sheet %, failed to score %,
first-half goals %, goals by 15-minute band and average cards. Every metric carries its sample size. Finished means state 5
with both scores, judged like Calls (awarded, void and not-played results are left out). Goal times and cards come from
match events: matches without events are left out of those metrics (and say so in `notes`); with none, those metrics are
omitted. The panel is cached for 5 minutes. It carries the information line above, like every stats area.

## Future: our own AI models

Not built, and nothing here uses AI today. If Touchline adds models later, they'd be built in-house (for POPIA and cost:
no fan data goes to an outside AI service) and each would plug in as **one more prediction source**, scored by the same
track record. A model is shown to fans **only if its track record beats fan picks** over a meaningful number of matches.

1. **A stats model** on touchline-sync's match history: an Elo rating per team plus a Poisson goals model (home and away
   scoring rates, adjusted for opponent strength), giving home/draw/away shares. Explainable and cheap to run.
2. **A text model** trained on Calls reasoning, with picks plus posts as labels (did fans who wrote this kind of reasoning
   pick right?). It would start as a simple classifier and only later become a small multilingual model that handles
   South African languages. Text would still never leave Touchline's own systems, and the same content rules apply.
