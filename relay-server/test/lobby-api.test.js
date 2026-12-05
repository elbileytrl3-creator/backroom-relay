"use strict";
const test = require("node:test");
const assert = require("node:assert/strict");
const { Readable } = require("node:stream");
const { createLobbyApi } = require("../supabase-lobbies");

function request(method, body) {
    return Readable.from(body === undefined ? [] : [JSON.stringify(body)], { objectMode: false });
}
async function invoke(api, method, path, body) {
    const req = request(method, body);
    req.method = method;
    const headers = {};
    let raw = "";
    const res = {
        writeHead(status, values) { this.statusCode = status; Object.assign(headers, values); },
        end(value) { raw = value || ""; }
    };
    await api.handle(req, res, new URL(path, "http://localhost"));
    return { status: res.statusCode, headers, body: raw ? JSON.parse(raw) : {} };
}
function fakeFetch(calls, responseBody = []) {
    return async (url, init) => {
        calls.push({ url, init });
        return {
            ok: true, status: 200,
            async text() { return JSON.stringify(responseBody); }
        };
    };
}

test("rejects malformed game id before querying Supabase", async () => {
    const calls = [];
    const api = createLobbyApi({ supabaseUrl: "https://example.supabase.co", serviceKey: "server-only",
        fetch: fakeFetch(calls) });
    const result = await invoke(api, "GET", "/api/lobbies?game_id=Bad_ID");
    assert.equal(result.status, 400);
    assert.equal(result.body.error, "invalid_game_id");
    assert.equal(calls.length, 0);
});

test("creates a lobby scoped to game_id and sets defaults", async () => {
    const calls = [];
    const api = createLobbyApi({ supabaseUrl: "https://example.supabase.co", serviceKey: "server-only",
        now: () => new Date("2026-12-05T10:00:00.000Z"),
        fetch: fakeFetch(calls, [{ join_code: "ABC234", game_id: "test_game" }]) });
    const result = await invoke(api, "POST", "/api/lobbies/create", {
        game_id: "test_game", game_name: "Test Game", join_code: "ABC234", max_players: 5
    });
    assert.equal(result.status, 201);
    assert.equal(result.body.lobby.game_id, "test_game");
    const inserted = JSON.parse(calls[0].init.body);
    assert.equal(inserted.current_players, 1);
    assert.equal(inserted.is_public, true);
    assert.equal(inserted.is_started, false);
    assert.equal(inserted.last_ping, "2026-12-05T10:00:00.000Z");
    assert.match(calls[0].url, /\/rest\/v1\/lobbies$/);
});

test("rejects invalid player limits and room codes", async () => {
    const calls = [];
    const api = createLobbyApi({ supabaseUrl: "https://example.supabase.co", serviceKey: "server-only",
        fetch: fakeFetch(calls) });
    const badCode = await invoke(api, "POST", "/api/lobbies/create", {
        game_id: "test_game", join_code: "OOOOOO", max_players: 4
    });
    const badLimit = await invoke(api, "POST", "/api/lobbies/create", {
        game_id: "test_game", join_code: "ABC234", max_players: 1
    });
    assert.equal(badCode.status, 400);
    assert.equal(badLimit.status, 400);
    assert.equal(calls.length, 0);
});

test("public listing is filtered by game id and active public rooms", async () => {
    const calls = [];
    const api = createLobbyApi({ supabaseUrl: "https://example.supabase.co", serviceKey: "server-only",
        fetch: fakeFetch(calls, []) });
    const result = await invoke(api, "GET", "/api/lobbies?game_id=backrooms");
    assert.equal(result.status, 200);
    assert.match(calls[0].url, /game_id=eq\.backrooms/);
    assert.match(calls[0].url, /is_public=eq\.true/);
    assert.match(calls[0].url, /is_started=eq\.false/);
});

test("returns service unavailable when server secrets are not configured", async () => {
    const api = createLobbyApi({ supabaseUrl: "", serviceKey: "", fetch: fakeFetch([]) });
    const result = await invoke(api, "GET", "/api/lobbies?game_id=backrooms");
    assert.equal(result.status, 503);
    assert.equal(result.body.error, "lobby_api_not_configured");
});
