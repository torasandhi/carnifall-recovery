# Carnifall recovery backend — private thesis prototype

## Start

Run this from this backend folder:

```powershell
dotnet run
```

The backend listens at `http://127.0.0.1:3000` by default and automatically loads the existing credential at:

```text
%USERPROFILE%\.credentials\CarnifallRecovery\firebase-admin.json
```

No Steam Web API key, authentication ticket, or backend Steam AppID setting is required. Steam's AppID remains configured in the Unreal project for ordinary Steam sessions.

Optional overrides (not needed on Tora's current machine): `GOOGLE_APPLICATION_CREDENTIALS` or `Firebase__CredentialsPath` for the credential path; `GOOGLE_CLOUD_PROJECT` for the project ID; `ASPNETCORE_URLS` to expose the backend to a private test network. Never ship the Firebase credential in the game or commit it.

Keep Firebase on Spark without linked billing. This program does not enable billing or paid Firestore TTL. Reads, writes and ordinary deletes still consume the Spark quotas; exceeding a quota can make cloud recovery unavailable. This backend is for thesis evaluation, not a publicly secured game service.

## Implemented flow

1. Main Menu makes one asynchronous unfinished-match lookup once a Steam player identity is available (up to ten seconds for initial identity readiness). Normal menu use is not blocked while checking. NULL/LAN does not perform cross-launch lookup because its identity is not stable across restarts.
2. `GET /players/{playerId}/unfinished-match` checks saved participants and intentional departures, ignores closed/expired matches, and returns the most recently active eligible match. HTTP 204 means no match.
3. A native C++ popup offers **Resume** or **Not Now**. No Blueprint asset edits are required. Not Now only dismisses the popup for this run; it does not delete the server checkpoint.
4. Resume reuses the existing atomic hosting claim/renewal/expiry flow. One eligible client obtains permission, downloads the checkpoint and creates the replacement lobby. Other clients wait for the approved host to publish its session ID, then find/join that replacement session. A failed search does not independently grant hosting permission.
5. Lobby ready/start and gameplay-readiness restoration remain unchanged. Recovery does not skip the lobby or start gameplay automatically.
6. Cancel/timeout stops recovery requests/search. A late lookup after normal session creation/join cannot reopen the Resume prompt.

A live original host without a published replacement session retains its permission. Resume waits rather than creating a duplicate; this is not a separate mechanism for joining an ordinary running match. Normal invites/join behavior remains separate.

## Expiry and deletion

Checkpoints (first save or strictly newer valid versions) and successful host claims/renewals refresh `expiresAt` to 24 hours ahead. Rejected requests, stale/duplicate checkpoint versions (`already_saved`), host releases, and departure records do not extend `expiresAt`. This is a **24-hour inactivity window**, not a hard limit on the duration of a healthy active match.

Expired matches become unavailable immediately to lookup, claim and download. While this backend is running, a background worker checks every five minutes and transactionally deletes up to 100 expired documents per pass. It rechecks each document so a concurrent renewal cannot be deleted based on an old query result. If the backend is stopped, physical deletion waits until it is running again.

Older documents without `expiresAt` use their Firestore update time plus 24 hours for eligibility. On backend startup, the worker scans existing documents in pages of 100 and adds that expiry to legacy records (or deletes them if already expired). This one-time-per-startup compatibility pass consumes ordinary reads/writes/deletes. Intentional leave tracking and explicit finished-match deletion remain in place.

## Identification, not account authentication

Unreal sends the serialized player identity in `X-Recovery-Player` (and `playerId` in host/leave request bodies). Steam sessions use the account's Steam identity; LAN tests retain their existing NULL identity. The backend checks membership/departures and the existing host token/attempt/lease, but **does not verify account ownership with Steam**. Someone able to contact this private backend could supply another player's ID. Do not expose it publicly.

The host coordination token is not a Steam Web API key. It is generated automatically and remains necessary for single-host coordination.

## Review and verification

- Search game logs for `CFRESUME`, `CFRECOVERY`, and `CFBACKEND`.
- `GET /health` checks the HTTP server only, not database access.
- No startup login screen, Steam ticket exchange, or paid service provisioning is performed.
- Local recovery fallback exists for the specific case where the original listen host's **first** checkpoint upload cannot connect (`ConnectionError`). In that mode, the preselected backup host keeps the in-memory checkpoint and creates a local recovery session. Once the backend accepts a match, a later backend outage does **not** automatically switch to local mode or allow unilateral hosting without permission.
- Removing the cloud backend dependency for full release remains a separate release decision beyond this thesis prototype.
- Rebuild the Unreal Development executable before reviewing the new native UI and startup behavior. C# compilation alone does not validate the Unreal integration.

## LAN session/host selection harness

The game repository contains `Build/Scripts/Recovery/README.md`, C# Gauntlet test
nodes, and a native controller for scenarios 1–10. Use your existing RunUAT workflow
with a `CarnifallTests.Recovery...Test` class. No Python is required. Both sides must
be rebuilt: permission replies include
their MatchId, and release requests include the attempt so a delayed old release
cannot revoke a newer permission that reused the same process token.

Each C# node owns its HTTP fault relay, process termination, assertions and Gauntlet
artifacts. It uses new room/match identities and marks only its captured participants
as left afterward unless retention was requested. Earlier Python-runner records in
`Saved/RecoveryTests` remain historical evidence. Complete restored-value correctness
is a separate stage; the guide describes the exact process-kill and connection-loss
boundaries exercised by these session/host-selection tests.
