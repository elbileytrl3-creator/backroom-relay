# Unity Multi-Game Relay V2

This folder contains the first reusable Unity client-side modules for the shared multiplayer foundation.

## Contents

- `Runtime/MultiGameRelayClient.cs`: raw WebSocket relay client for protocol V2.
- `Runtime/MultiGameIdentity.cs`: one ScriptableObject configuration per game.

## Setup

1. Copy `unity/MultiGameRelay/Runtime` into `Assets/Plugins/MultiGameRelay/Runtime`.
2. In Unity, create an asset using **Assets → Create → MultiGame → Identity**.
3. Set a unique lowercase `gameId` for each game (for example `backrooms`, `forest`, `horror_one`). IDs may contain lowercase letters, digits, underscores and hyphens.
4. Set the relay WebSocket URL, display name and player limit.
5. Keep Steam App ID at `480` for shared development testing; use each game's own App ID for its release build.
6. Toggle optional voice and save-slot modules per game.

## Relay client

The low-level client is intentionally separate from FishNet at this stage. Subscribe to `MessageReceived`, connect as host/client, and call `Pump()` each Unity frame on the main thread.

Host handshake: `[0x11][gameIdLength][gameId ASCII][6-byte room code][maxPlayers]`.

Client handshake: `[0x12][gameIdLength][gameId ASCII][6-byte room code]`.

The maximum player count includes the host. The server accepts 2..255.

After acceptance:
- Host -> client: `[0x03][clientId][opaque payload]`
- Client -> host: `[0x04][opaque payload]`
- Server -> host: `[0xA3][clientId][opaque payload]`
- Server -> client: `[0xA3][opaque payload]`
- Server notifications: `0xA1 clientId` joined, `0xA2 clientId` left.
- Status: `0xA0` accepted, `0xE1` room already exists, `0xE2` invalid handshake/room, `0xE3` room full.

## Integration status

This is not yet a FishNet `Transport` subclass. FishNet's exact installed package revision and transport API must be pinned before writing the adapter; this avoids shipping a class that does not compile against the user's installed version. Existing Backrooms transport/scripts remain untouched.

The relay server keeps protocol V1 for existing Backrooms builds and uses V2 room keys scoped by `gameId`. Do not deploy server changes as part of this Unity package step.
