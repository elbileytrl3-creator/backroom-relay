# Backrooms Relay — shared multiplayer infrastructure

This repository supports two relay protocols:

- **V1 (legacy):** kept intact for the existing Backrooms build.
- **V2 (multigame):** isolates rooms by `game_id` and enforces the host's player limit.

The lobby REST API is mounted on the same Render service under `/api/lobbies`. It is additive: existing V1/V2 WebSocket clients continue to work.

## Render environment variables

Set these in the Render service dashboard (Environment), then deploy:

- `SUPABASE_URL`: the Supabase project URL.
- `SUPABASE_SERVICE_ROLE_KEY`: the server-side service-role key.

**Never put the service-role key in Unity, a ScriptableObject, GitHub, a client build, or a public log.** It belongs only in Render's secret environment variables.

The relay health endpoint is `/health`. It reports whether the lobby API has both environment variables configured.

## Lobby REST API

All requests and responses use JSON except the public list query.

| Method | Route | Purpose |
|---|---|---|
| GET | `/api/lobbies?game_id=your_game` | List recent public, not-yet-started rooms for one game |
| POST | `/api/lobbies/create` | Create a lobby row |
| POST | `/api/lobbies/join` | Validate a room code and return its lobby |
| POST | `/api/lobbies/heartbeat` | Update `last_ping`, optional player count and started state (requires host token) |
| POST | `/api/lobbies/delete` | Delete a room when its host closes it (requires host token) |

Example create request:

```json
{
  "game_id": "backrooms",
  "game_name": "Backrooms",
  "join_code": "ABC234",
  "room_name": "Partie publique",
  "max_players": 4,
  "is_private": false,
  "is_public": true,
  "language": "fr",
  "use_mic": true
}
```

Every operation is scoped to `game_id`. Room codes are unique per game, so two different games may use the same six-character code. On creation the API returns a random `host_token` once; keep it in host memory and send it with heartbeat/delete requests. Only its SHA-256 hash is stored in Supabase. Never expose the token in public room listings. Create requests are rate-limited per source IP. The WebSocket V2 relay independently scopes active rooms by game ID and enforces the actual connection limit; the lobby's player count is informational and should be refreshed by the host.

## Supabase schema

The existing `public.lobbies` table is retained for compatibility. The multigame metadata migration adds:

- `game_id` and `game_name` (already present from the earlier multigame migration)
- `current_players` (default 1)
- `is_started` (default false)
- `created_at` (default now)
- `host_token_hash` (stores only the hash of the host's private room-management token)
- a unique index on `(game_id, join_code)`

The old Backrooms client still talks to Supabase directly. **Do not enable RLS or revoke its existing table grants until that client has been migrated to this API**, otherwise its current lobby flow will stop working. The current table is exposed to the anon/authenticated roles while RLS is disabled; this is a known security issue to resolve during migration.

## Unity integration status

- `MultiGameIdentity`: per-game settings asset (game ID, display name, relay URL, player limit, Steam App ID and feature flags).
- `MultiGameRelayClient`: raw WebSocket V2 client, intentionally separate from FishNet.
- **FishNet 4.7.2R transport adapter is not yet included.** The adapter must be built and compiled against the exact FishNet 4.7.2R transport API before it is treated as ready.
- Voice and Steam invitations are separate reusable modules; the existing Backrooms voice implementation is to be retained and decoupled, not replaced.

## Tests

Run from `relay-server`:

```bash
npm ci
npm test
```

The GitHub Actions workflow runs the Node tests on pushes to `multigame-v2-prototype` and pull requests targeting `main`.

## Deployment safety

The code changes on `multigame-v2-prototype` do not alter the live Render service until that branch is deployed. Configure the Render secrets before deployment if you want the new lobby API active. Keep the existing production service on its current deployment until the legacy Backrooms client has been regression-tested.
