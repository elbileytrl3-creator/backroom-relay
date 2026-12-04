# Relay protocol V2 — multigame

## Compatibility

- V1 remains unchanged for the existing Backrooms build.
- V2 uses a separate handshake and a room namespace containing gameId.
- After handshake, V1 and V2 use the same FishNet packet forwarding frames.

## V1 handshake (existing)

- Host: [0x01][6 ASCII room-code bytes]
- Client: [0x02][6 ASCII room-code bytes]

V1 rooms are stored under legacy:<roomCode>.

## V2 handshake

gameId must be 1–48 lowercase ASCII characters matching [a-z0-9_-], beginning with a letter or digit. Room codes are six characters from ABCDEFGHJKLMNPQRSTUVWXYZ23456789.

- Host: [0x11][gameIdLength:1][gameId ASCII][roomCode:6][maxPlayers:1]
- Client: [0x12][gameIdLength:1][gameId ASCII][roomCode:6]

maxPlayers includes the host and must be 2–255. The Relay enforces this limit before accepting a new client. V2 rooms are stored under game:<gameId>:<roomCode>, so two games may use the same room code without sharing clients.

## Response and data frames

- 0xA0: handshake accepted.
- 0xA1, clientId: new client notification to host.
- 0xA2, clientId: client disconnected; 0xFF means host disconnected.
- 0xA3: forwarded FishNet data packet.
- 0xE1: room already exists.
- 0xE2: room not found or invalid handshake.
- 0xE3: room full (V2).

After handshake, data routing remains compatible with current RelayTransport.cs framing:
- Host to client: [0x03][clientId][channelId][length:4 little-endian][payload]
- Client to host: [0x04][channelId][length:4 little-endian][payload]

## Security note

gameId is a namespace, not an authentication credential. It prevents accidental cross-game room collisions but does not prove that a client owns a particular Steam App ID. Production lobby authorization and Supabase writes must be handled separately by a trusted API or Edge Function. Never put a Supabase service-role key in a Unity client.

## Deployment

This branch is a prototype only. Do not deploy it to the existing Render service until a V2 Unity transport is implemented and V1/V2 integration tests pass.
