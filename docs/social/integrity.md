# Integrity

What the social module does so that what fans publish can't be faked, quietly changed or removed. It works in
layers, and they don't all give the same guarantee. Some **prevent** a change outright. Others only **detect** it
afterwards, then hide what was changed and raise an alarm. The table in section 11 ("Prevented, detected, or neither") says
which is which for each kind of attacker. In short:

- **Another fan, a bug in the app, or anyone using the API:** prevented. Nobody can post as someone else, edit
  someone else's words, backdate, vote after kickoff or score a Call by hand.
- **Someone who steals the API's database password (`social_api_user`):** the database still refuses deletes,
  rewrites, backdating, late Calls and votes, unbalanced resolutions and points outside the formula. But it can't
  check signatures, so a **new** record inserted with a forged signature is only **detected**, by the background
  verifier within about a minute, then hidden and reported. It's served as genuine until then.
- **Someone with the database owner's password (or us):** can switch triggers off. Every such change is
  **detected** by the verifier and by anyone verifying records or chains. History before a published checkpoint
  can't be rewritten without the published root no longer matching.

## 1. Token identity

Every write needs a Supabase access token. The API checks its signature against the project's public keys
(JWKS), its issuer (this Supabase project) and its audience (`authenticated`), exactly like touchline-api. The
author of anything written is always the token's `sub`, looked up in `app.users`; a user id in a request body
is never trusted. The SignalR hub uses the same token (sent as `access_token` in the query string, because
browsers can't send headers on WebSockets), so a chat message can't claim another sender either.

## 2. Ownership checks in the API

Only a post's author can edit it, only within the edit window, and only as a new revision. Only moderators
can hide or unhide content, and the API has no route that changes what someone else wrote. Private rooms
check membership on every join and every message. You can't vote on your own Call.

## 3. Database grants and triggers

The API connects as `social_api_user`, which can only:

- read `football` and a handful of `app.users` columns (no email, no password hash);
- `INSERT` and `SELECT` in `social`;
- `UPDATE` only flags and counters (`is_hidden`, `upvotes`, `post_count`, a Call's resolution fields and so on).
  It can never `UPDATE` a column that holds what someone wrote, and it has no `DELETE` or `TRUNCATE`.

Triggers back this up for **every** role, including the database owner, unless someone drops them first:

- **Append-only:** `DELETE` and `TRUNCATE` are refused on every social table; published columns (body, author,
  time, hash, signature, ledger link) can't be updated; ledger entries, revisions, votes and mod actions can't
  be updated at all.
- **No backdating:** every signed row must carry the current time (within a couple of minutes), so nothing can
  be inserted with an old timestamp to look like it was there all along.
- **Calls before kickoff:** a Call must lock at the fixture's kickoff (`football.fixtures.starting_at`) and can only
  be created before it, while the fixture is in a not-started state (not started, TBA or delayed). Votes stop at
  the **earlier** of the Call's lock and the fixture's current kickoff, so a kickoff the sync brings forward locks
  them too, and also as soon as the fixture leaves the not-started states. You can never vote on your own Call.
- **Resolutions are signed and balanced:** a Call can only change from open to won, lost or void together with its
  signed `call_resolution` row. The status, points and vote counts must match that row exactly, and its points
  must match the Call Score formula and stay within -10..20. A resolved Call can't be re-resolved.
- **Every row points at its own ledger entry:** a published row's `ledger_seq` must be the entry for that record
  type and id with the same content hash, so a row can't borrow another record's signature.
- **API rules backed up in the database:** a reply's parent is a top-level post in the same thread; a revision is
  by the post's author, of a take, numbered next and within the edit window; a Call sits on its own call post in
  the fixture's match thread.
- **Chains extend their head:** a ledger row must link to the current head of its chain.
- **Checkpoints and reports** keep what they were written with: only a report's status and a checkpoint's
  publishing fields can change.

## 4. Content hashes, signatures and hash chains

Every published record (thread, post, post revision, Call, Call vote, room message, moderator action, Call
resolution) is
turned into a **canonical record**: a fixed text format with a version line, the record type, and each field
in a fixed order written as `name=<byte length>:<value>` (null as `~`). Lengths make it unambiguous; the fixed
order makes it reproducible. Its SHA-256 is the **content hash**, stored on the row.

Each record is then appended to a **hash chain** in `social.ledger`: one chain per thread (`thread:{id}`), one
per room (`room:{id}`), plus `threads` (thread openings) and `mod` (moderation). The entry hash covers the
chain name, the record type and id, the content hash, the **previous entry's hash** and the time. Change or
remove any record and every link after it breaks. `UNIQUE (chain, prev_hash)` means a chain can never fork:
two entries can't claim the same predecessor.

Each entry hash is **signed** with ECDSA P-256 (64-byte IEEE P1363 signatures) by the service's active key.
The private key lives only in the hosting environment (Railway variables), never in the database, so someone
who can edit the database still can't produce a valid signature. Old public keys stay published after a key
rotation so old records still verify. The public keys are at `GET /api/v1/social/integrity/keys`.

The row, its ledger entry and the signature are written in **one transaction** holding an advisory lock on the
chain, so a record never exists without its signature and two writers can't race on the same chain head.

## 5. Edits are signed revisions

A post's text is never overwritten. An edit is a new `post_revisions` row, signed and chained like any other
record, and the API shows the latest revision with "edited". Anyone can list every version of a post.
Moderators don't edit either: they hide (a flag), and the hide itself is a signed record in the `mod` chain
with the moderator and the reason.

## 6. Daily signed checkpoints

Once a day the service records every chain's head and a **root hash** over all of them, signed, in
`social.checkpoints`. A GitHub Actions workflow in a public repo copies the latest checkpoint into a dated
file every day. Once a root hash is public, history before it can't be rewritten (even by us, with database
access and the signing key) without the published root no longer matching.

## 7. Private fields are encrypted

Who filed a report and the report's note are encrypted by the API before they reach the database, with
AES-256-GCM. The context (`report:reporter`, `report:note`) is bound in as associated data, so a ciphertext
copied into another column or row fails to decrypt instead of decrypting to something misleading. Keys come
from the environment and can rotate: new values use the active key, old keys still decrypt.

To stop one person reporting the same item twice without storing who they are, each report has a
`reporter_lookup`: an HMAC-SHA256 of the target and the user id under a separate, fixed lookup key. It can be
matched but not reversed or guessed without the key. Moderators see a reporter only when they explicitly ask
to, and that request is itself logged as a moderator action.

## 8. Hiding hides everything inside

Hiding is the only takedown (nothing is deleted). A hidden post, or any post in a hidden thread, is a placeholder
for everyone but moderators: no text, no author. The same goes for messages in a hidden room, which also can't be
joined live. Its connected fans get `room_hidden` and are taken out of the room. Moderators still see the content,
marked hidden, so they can review it. Nothing new can be posted, edited, voted on or called into a hidden thread
or room.

## 9. Scoring only trusts what verifies

Before a Call is scored, its record is recomputed from its row and checked against its hash, its ledger entry and
the signature. Every vote is checked the same way before it's counted. A Call that fails is flagged and skipped
from then on (it never blocks the queue); a vote that fails isn't counted. Votes cast at or after the real kickoff
aren't counted either. The outcome is written as a signed `call_resolution` record in the thread's chain, in the
same transaction as the Call's status, with the votes counted and how many were left out (late or invalid). The
leaderboard, reputation and `GET /calls/{id}` show only resolutions that have that record and that the verifier
hasn't flagged. A status or points written straight into the database read as an open Call.

## 10. The background verifier

The database can't check ECDSA signatures. `Workers/IntegrityVerifier` makes up for that: every minute it walks
every chain from where it last stopped (`social.chain_verification`) and checks each entry's link to the one
before, its entry hash and its signature. It also recomputes the record itself from its row and compares it with
the stored and ledger hashes. On any failure it:

1. records it in `social.integrity_failures` (append-only);
2. hides what readers would see (the thread, post or room message; a revision's or a Call's post) as a signed
   `integrity_hide` moderator action with no moderator: the system;
3. logs at **Critical**, and counts it in `GET /api/v1/social/health` (`integrity.integrityFailures`, durable).

Responses carry `verified`: `true` once the record's chain has been verified past it, `false` if it failed (and
it's then hidden), `null` while it hasn't been checked yet (a minute or so after it's written).

## 11. Prevented, detected, or neither

| Attack | Fan / API user | Has the API's DB password | Has the owner's DB password (or us) |
|---|---|---|---|
| Post or message under someone else's name | prevented (author from the token) | **detected** within about a minute (forged signature), then hidden; served as genuine until then | detected, then hidden |
| Change what someone wrote | prevented (no route, column grants) | prevented (no UPDATE on published columns; triggers) | detected (triggers off), then hidden |
| Delete a post, message, vote or ledger entry | prevented | prevented (no DELETE; triggers) | detected (the chain no longer links) |
| Backdate a record | prevented | prevented (current-time trigger) | detected (entry hash or chain mismatch) |
| Call or vote after the real kickoff | prevented (API) | prevented (triggers use the fixture's current kickoff and state) | detected only if the Call or vote row itself is changed |
| Score a Call by hand or with wrong points | prevented (no route) | prevented (resolution must be a signed row matching the formula); an unsigned forgery isn't shown | a forged resolution row is detected by the verifier and not shown or scored |
| Inflate a Call's disagree share with fake votes | prevented | votes are verified before counting: fakes aren't counted | same |
| Rewrite history before a published checkpoint | n/a | n/a | detected by anyone (the published root no longer matches) |
| Read who filed a report | prevented (encrypted; reveal logged) | prevented without the encryption key | prevented without the encryption key (keys live outside the database) |

The signing key and the encryption keys live only in the hosting environment, never in the database. Someone with
both the database owner's password **and** the hosting variables could sign new records. Only the daily published
checkpoints still bound what they could do to history.

## 12. What Supabase already does, and one switch to turn on

Supabase encrypts the database at rest (AES-256) and in transit (TLS). The API refuses to start in Staging or
Production unless its connection string uses `SSL Mode=Require`. On the server side, **"Enforce SSL on incoming
connections" must be switched on** in the Supabase dashboard (Database settings) so no client can connect
without TLS. That's a dashboard setting for the project owner (listed under "needs other owners").

## Keys

All keys come from configuration (Railway variables in hosting, `.env` locally), never from the database or
the repo. Startup refuses to run in Staging or Production without them; Development and Testing generate
throwaway keys (signatures made with them don't verify after a restart).

| Setting | What |
|---|---|
| `Social__Integrity__SigningKeys__N__Id`, `__PrivateKeyPem`, `__PublicKeyPem` | ECDSA P-256 signing keys (PKCS#8 PEM). A PEM may be on one line with literal `\n`. |
| `Social__Integrity__ActiveSigningKeyId` | The key that signs new records (default: the first key with a private half) |
| `Social__Integrity__EncryptionKeys__N__Id`, `__Key` | AES-256-GCM keys, base64 of 32 random bytes |
| `Social__Integrity__ActiveEncryptionKeyId` | The key that encrypts new values (default: the first) |
| `Social__Integrity__LookupKey` | HMAC-SHA256 key for "already reported" lookups, base64 of 32 bytes. **Never rotate it.** |

**Making keys.** `dotnet run --project tools/Touchline.Social.KeyGen` prints ready-to-paste lines. Or with openssl:

```bash
openssl ecparam -name prime256v1 -genkey -noout | openssl pkcs8 -topk8 -nocrypt   # signing key (PEM)
openssl rand -base64 32                                                           # encryption key / lookup key
```

The output is secret: put it in the password manager and the host's variables only.

**Rotating the signing key.** Add the new key as another `SigningKeys` entry with its private PEM, set
`ActiveSigningKeyId` to it, and keep the old key's entry with only its `PublicKeyPem`, so everything it signed
still verifies. `GET /api/v1/social/integrity/keys` lists every key with `active` marking the current one.
**Rotating an encryption key** works the same way: add it, make it active, keep the old one so old reports
still decrypt.

## Checkpoints

**What a checkpoint is.** Every chain's newest entry (its head: chain name, seq and entry hash) and a **root hash**
over all of them, signed with the service's key, saved in `social.checkpoints`. The root is the SHA-256 of a
canonical `checkpoint` record: `created_at`, `last_seq`, and the heads sorted by chain name, one per line as
`<chain> <seq> <entry hash hex>` (`Core/Integrity/Checkpoint.cs`).

**When.** `Workers/CheckpointWorker` makes one every day at `Social:Checkpoint:Hour` (default 3, South African time). If
the service was down at that hour it catches up when it starts, and an existing checkpoint since the scheduled
time counts, so restarts and extra instances don't make extras. A moderator can make one any time with
`POST /api/v1/social/admin/checkpoints`.

**Reading them.** `GET /api/v1/social/integrity/checkpoints/latest` and `GET /api/v1/social/integrity/checkpoints?page=`.
Each one comes with `rootMatches` (the root recomputed from the heads) and `signatureValid`.

**Publishing them.** A checkpoint only protects history once it's somewhere we can't quietly change. The plan is a
public GitHub repo, **TouchlineZA-dev/social-ledger**, with the workflow in
[checkpoints/social-ledger-publish.yml](checkpoints/social-ledger-publish.yml). Every day it calls
`GET /integrity/checkpoints/latest`, refuses one that doesn't check out, and commits it as
`checkpoints/YYYY-MM-DD.json` (never overwriting a day's file), plus the public keys. The API needs no GitHub token:
the public repo pulls from the public endpoint. Git history and GitHub's own timestamps then show the root
existed on that day. If anyone later rewrote a post, removed a message or re-signed a chain, the chain heads would
no longer lead to the published root.

To set it up (needs other owners): create the public repo, copy the workflow to `.github/workflows/publish.yml`,
and set the repository variable `SOCIAL_API_URL` to the production base URL.

**Checking history against a published checkpoint.** For each head in the file, call
`GET /api/v1/social/integrity/chains/{chain}/verify?limit=5000` (continue with `fromSeq=nextFromSeq`). The walk must
be `ok` and pass through the published seq with the published entry hash. Then recompute the root from the
file's heads and compare it with `rootHash`.

### Verify a post yourself with openssl

You don't have to trust the API's own `ok`. With the public key and openssl you can check that a record's ledger
entry was signed by Touchline, and recompute the hashes yourself.

1. **Get the public key** from `GET /api/v1/social/integrity/keys` and save the `spki` of the key whose `id` you
   need as a PEM file:
   ```bash
   KEY_ID=k-2026-11; SPKI=$(curl -s "$API/api/v1/social/integrity/keys" | jq -r --arg k "$KEY_ID" '.keys[] | select(.id == $k) | .spki')
   { echo "-----BEGIN PUBLIC KEY-----"; echo "$SPKI" | fold -w 64; echo "-----END PUBLIC KEY-----"; } > touchline.pem
   ```
2. **Get the record's ledger data** from `GET /api/v1/social/integrity/records/post/{id}`: `entryHash` (hex),
   `signature` (base64, 64 bytes: r then s, the IEEE P1363 form) and `keyId`.
   ```bash
   V=$(curl -s "$API/api/v1/social/integrity/records/post/123")
   echo "$V" | jq -r .entryHash | xxd -r -p > entry.bin                    # the 32 bytes that were signed
   SIG=$(echo "$V" | jq -r .signature | base64 -d | xxd -p -c 64)
   ```
3. **Convert the signature to DER** (what openssl expects) and verify. The signature is over SHA-256 of the
   32-byte entry hash:
   ```bash
   printf 'asn1=SEQUENCE:sig\n[sig]\nr=INTEGER:0x%s\ns=INTEGER:0x%s\n' "${SIG:0:64}" "${SIG:64:64}" > sig.cnf
   openssl asn1parse -genconf sig.cnf -out sig.der -noout
   openssl dgst -sha256 -verify touchline.pem -signature sig.der entry.bin   # prints "Verified OK"
   ```
4. **Recompute the hashes** (optional, the strongest check). The content hash is SHA-256 of the record's
   canonical bytes:
   ```
   touchline-social/v1
   type=post
   id=<len>:<value>
   thread_id=<len>:<value>
   parent_id=~                      (null)
   author_id=<len>:<value>
   kind=<len>:<value>
   body=<len>:<value>               (the original text: revision 0)
   created_at=27:2026-11-28T13:05:00.123456Z
   ```
   Each line is `name=<UTF-8 byte length>:<value>` and ends with `\n`. Field order and names for every record type
   are in `src/Touchline.Social.Core/Integrity/Records.cs`. The entry hash is SHA-256 of the canonical
   `ledger_entry` record with fields `chain`, `record_type`, `record_id`, `content_hash` (hex), `prev_hash` (hex)
   and `created_at`. The verification response gives every value you need for that second step. If your
   recomputed entry hash equals `entryHash` and step 3 says "Verified OK", the record is exactly what Touchline
   published.
