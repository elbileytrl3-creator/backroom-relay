# Unity Multi-Game Relay V2 — first client module

This folder contains a Unity-side WebSocket client for the V2 handshake implemented by `relay-server/server.js`.

## Files

- `Runtime/MultiGameRelayClient.cs`: raw relay client, deliberately independent of FishNet for this first integration step.

## Unity setup

1. Copy `unity/MultiGameRelay/Runtime` into `Assets/Plugins/MultiGameRelay/Runtime` (or package it as a UPM package later).
2. Requires a Unity API compatibility profile that exposes `System.Net.WebSockets.ClientWebSocket` (Unity 6 / .NET Standard 2.1).
3. Use your Render WebSocket endpoint, e.g. `wss://your-relay-host`.
4. Create a client instance, subscribe to `MessageReceived`, connect as host/client, and call `Pump()` every frame from Unity's main thread.
5. Dispose or call `DisconnectAsync()` when leaving the room.

## Protocol V2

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

## Important scope

This is the low-level V2 WebSocket client, not yet a FishNet `Transport` subclass. The next step is to wrap it in a FishNet transport after matching the exact FishNet version and transport API used by each Unity project. Existing Backrooms transport/scripts remain untouched.

Events are queued from the socket receive task and dispatched only when `Pump()` is called, so Unity-facing subscribers can safely handle them from `Update()`.
