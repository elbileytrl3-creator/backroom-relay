"use strict";

const test = require("node:test");
const assert = require("node:assert/strict");
const WebSocket = require("ws");
const { createRelayServer, parseHandshake } = require("../server");

function hostHandshake(gameId, code, maxPlayers) {
    const id = Buffer.from(gameId, "ascii");
    return Buffer.concat([Buffer.from([0x11, id.length]), id, Buffer.from(code, "ascii"), Buffer.from([maxPlayers])]);
}

function clientHandshake(gameId, code) {
    const id = Buffer.from(gameId, "ascii");
    return Buffer.concat([Buffer.from([0x12, id.length]), id, Buffer.from(code, "ascii")]);
}

function connect(url, handshake) {
    return new Promise((resolve, reject) => {
        const ws = new WebSocket(url);
        ws.once("error", reject);
        ws.once("open", () => ws.send(handshake));
        ws.once("message", data => resolve({ ws, status: data[0] }));
    });
}

function close(ws) {
    return new Promise(resolve => {
        if (!ws || ws.readyState === WebSocket.CLOSED) return resolve();
        ws.once("close", resolve);
        ws.close();
    });
}

test("V1 handshake remains accepted", () => {
    const parsed = parseHandshake(Buffer.concat([Buffer.from([0x01]), Buffer.from("ABC234")]));
    assert.equal(parsed.version, 1);
    assert.equal(parsed.role, "host");
    assert.equal(parsed.code, "ABC234");
});

test("V2 host and client handshake are parsed with game isolation key", () => {
    const host = parseHandshake(hostHandshake("game_one", "ABC234", 4));
    const client = parseHandshake(clientHandshake("game_one", "ABC234"));
    assert.equal(host.version, 2);
    assert.equal(host.gameId, "game_one");
    assert.equal(host.maxPlayers, 4);
    assert.equal(client.role, "client");
    assert.equal(client.gameId, "game_one");
});

test("malformed game IDs, codes and player limits are rejected", () => {
    assert.equal(parseHandshake(hostHandshake("Bad ID", "ABC234", 4)).error, 0xE2);
    assert.equal(parseHandshake(hostHandshake("game", "AAAAAA", 1)).error, 0xE2);
    assert.equal(parseHandshake(clientHandshake("game", "ABC!34")).error, 0xE2);
});

test("V2 rooms are isolated by gameId and enforce maxPlayers", async t => {
    const relay = createRelayServer({ logger: { log() {}, error() {} } });
    await new Promise(resolve => relay.httpServer.listen(0, "127.0.0.1", resolve));
    const url = "ws://127.0.0.1:" + relay.httpServer.address().port;
    const sockets = [];
    t.after(async () => {
        await Promise.all(sockets.map(close));
        await new Promise(resolve => relay.httpServer.close(resolve));
    });

    const hostA = await connect(url, hostHandshake("game_a", "ABC234", 2));
    sockets.push(hostA.ws);
    assert.equal(hostA.status, 0xA0);

    const otherGame = await connect(url, hostHandshake("game_b", "ABC234", 2));
    sockets.push(otherGame.ws);
    assert.equal(otherGame.status, 0xA0);

    const clientA = await connect(url, clientHandshake("game_a", "ABC234"));
    sockets.push(clientA.ws);
    assert.equal(clientA.status, 0xA0);

    const full = await connect(url, clientHandshake("game_a", "ABC234"));
    sockets.push(full.ws);
    assert.equal(full.status, 0xE3);
});
