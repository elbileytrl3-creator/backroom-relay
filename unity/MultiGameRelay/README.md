# Unity Multi-Game Relay V2

This folder contains the first reusable Unity client-side modules for the shared multiplayer foundation.

## Contents

- `Runtime/MultiGameRelayClient.cs`: raw WebSocket relay client for protocol V2.
- `Runtime/MultiGameIdentity.cs`: one ScriptableObject configuration per game.
- `Runtime/MultiGameLobbyApi.cs`: Unity HTTP client for public lobbies, create/join, host heartbeat and delete.
- `Runtime/MultiGameSessionController.cs`: high-level Host / Join / Leave coordinator with periodic host heartbeat.
- `Runtime/FishNet/MultiGameRelayFishNetTransport.cs`: experimental FishNet 4.7.2R Transport adapter, written against the official 4.7.2 source tag.

## Setup

1. Copy `unity/MultiGameRelay/Runtime` into `Assets/Plugins/MultiGameRelay/Runtime`.
2. In Unity, create an asset using **Assets → Create → MultiGame → Identity**.
3. Set a unique lowercase `gameId` for each game (for example `backrooms`, `forest`, `horror_one`). IDs may contain lowercase letters, digits, underscores and hyphens.
4. Set the relay WebSocket URL, display name and player limit.
5. Keep Steam App ID at `480` for shared development testing; use each game's own App ID for its release build.
6. Toggle optional voice and save-slot modules per game.

## Relay client

The low-level `MultiGameRelayClient` remains independent from FishNet and is used internally by the transport adapter. If used directly, call `Pump()` each Unity frame on the main thread.

Host handshake: `[0x11][gameIdLength][gameId ASCII][6-byte room code][maxPlayers]`.

Client handshake: `[0x12][gameIdLength][gameId ASCII][6-byte room code]`.

The maximum player count includes the host. The server accepts 2..255.

After acceptance:
- Host -> client: `[0x03][clientId][opaque payload]`
- Client -> host: `[0x04][opaque payload]`
- Server -> host: `[0xA3][clientId][opaque payload]`
- Server -> client: `[0xA3][opaque payload]`
- Server notifications: `0xA1 clientId` joined, `0xA2 clientId` left; `0xA2 0xFF` tells a client that its host disconnected.
- Status: `0xA0` accepted, `0xE1` room already exists, `0xE2` invalid handshake/room, `0xE3` room full.

## FishNet 4.7.2R adapter (experimental)

The adapter subclasses `FishNet.Transporting.Transport` and targets the official FishNet 4.7.2 source tag (the Asset Store release reported by the project). It uses the relay as a reliable WebSocket transport; FishNet channel IDs are carried as reliable data and are not mapped to separate unreliable delivery. Host mode uses an in-process loopback for the host player with reserved FishNet connection ID `0`; relay-assigned remote IDs start at `1`.

Setup: copy the entire `Runtime` folder into your Unity project, add `MultiGameRelayFishNetTransport` to the NetworkManager GameObject, assign the `MultiGameIdentity` asset, select this transport in the NetworkManager Transport field, and set the room code before starting host/client. Do not remove FishNet or the existing Backrooms transport.

**Not yet verified in the Unity Editor.** Compile and run a two-build test before using it in a real playtest. Known current limitations: remote kick is not implemented in the relay protocol; all traffic is reliable (including traffic requested on FishNet's unreliable channel); a host must create the lobby/code before starting FishNet; the adapter is an experimental first pass and may need small API adjustments if the Asset Store package differs from the public 4.7.2 tag. Existing Backrooms transport/scripts remain untouched.

The relay server keeps protocol V1 for existing Backrooms builds and uses V2 room keys scoped by `gameId`. Do not deploy server changes as part of this Unity package step.


## Lobby API client

`MultiGameLobbyApi` derives its HTTP(S) base URL from the configured WebSocket relay URL. Use it like this:

1. Construct it with the same `MultiGameIdentity` asset used by the transport.
2. Host: call `CreateLobbyAsync` first and retain the returned six-character room code; the API client stores the host token in memory.
3. Start FishNet host using that same room code.
4. Host: call `HeartbeatAsync` periodically with the current player count and started state.
5. Joiner: call `JoinLobbyAsync` to validate the code, then set the transport room code and start the FishNet client.
6. Host: call `DeleteLobbyAsync` when closing the room.

The `SUPABASE_SERVICE_ROLE_KEY` belongs only in Render environment variables. Never put it in Unity or a client build. The join endpoint is a pre-check, not an atomic slot reservation; the WebSocket relay remains authoritative for the actual player limit. The current lobby list is public-only and filters to the configured `gameId`.


## Session controller

Add `MultiGameSessionController` to a persistent GameObject. Assign the scene's FishNet `NetworkManager`, the per-game `MultiGameIdentity` asset and the `MultiGameRelayFishNetTransport` component. UI buttons can call `CreateAndHostAsync`, `JoinAsync` and `LeaveAsync`. Call `SetGameStarted(true)` when the match begins. The controller refreshes the lobby row every 15 seconds by default.

This coordinator is a first integration layer, not a finished lobby UI. The host should create the database lobby before starting FishNet; joiners validate the row before opening the relay connection. The relay itself enforces the real player cap.
