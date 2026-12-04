"use strict";

const test = require("node:test");
const assert = require("node:assert/strict");
const WebSocket = require("ws");
const { createRelayServer } = require("../server");

let relay;
let address;

function receive(ws, timeoutMs = 1500) {
    return new Promise((resolve, reject) => {
        const timer = setTimeout(() => {
            ws.off("message", onMessage);
            reject(new Error("Timed out waiting for WebSocket message"));
        }, timeoutMs);
        function onMessage(data) {
            clearTimeout(timer);
            ws.off("message", onMessage);
            resolve(Buffer.from(data));
        }
        ws.on("message", onMessage);
    });
}

async function connectWithHandshake(frame) {
    const ws = new WebSocket(address);
    await new Promise((resolve, reject) => {
        ws.once("open", resolve);
        ws.once("error", reject);
    });
    ws.send(frame);
    return { ws, response: await receive(ws) };
}

function v1(role, code) {
    return Buffer.concat([Buffer.from([role === "host" ? 0x01 : 0x02]), Buffer.from(code)]);
}

function v2(role, gameId, code, maxPlayers = 4) {
    const id = Buffer.from(gameId, "ascii");
    return Buffer.from([
        role === "host" ? 0x11 : 0x12, id.length,
        ...id, ...Buffer.from(code),
        ...(role === "host" ? [maxPlayers] : [])
    ]);
}

test.before(async () => {
    relay = createRelayServer({ logger: { log() {}, error() {} } });
    await new Promise(resolve => relay.httpServer.listen(0, "127.0.0.1", resolve));
    address = "ws://127.0.0.1:" + relay.httpServer.address().port;
});

test.after(async () => {
    for (const ws of relay.wss.clients) ws.terminate();
    await new Promise(resolve => relay.httpServer.close(resolve));
});

test("legacy V1 host/client handshake still works", async () => {
    const host = await connectWithHandshake(v1("host", "ABC234"));
    assert.deepEqual([...host.response], [0xA0]);
    const hostJoinNotice = receive(host.ws);
    const client = await connectWithHandshake(v1("client", "ABC234"));
    assert.deepEqual([...client.response], [0xA0]);
    assert.deepEqual([...(await hostJoinNotice)], [0xA1, 1]);
    client.ws.close();
    host.ws.close();
});

test("V2 isolates identical room codes across game IDs", async () => {
    const hostA = await connectWithHandshake(v2("host", "game_alpha", "ABC234", 4));
    const hostB = await connectWithHandshake(v2("host", "game_beta", "ABC234", 4));
    assert.deepEqual([...hostA.response], [0xA0]);
    assert.deepEqual([...hostB.response], [0xA0]);

    const hostAJoinNotice = receive(hostA.ws);
    const clientA = await connectWithHandshake(v2("client", "game_alpha", "ABC234"));
    assert.deepEqual([...clientA.response], [0xA0]);
    assert.deepEqual([...(await hostAJoinNotice)], [0xA1, 1]);

    const hostBJoinNotice = receive(hostB.ws);
    const clientB = await connectWithHandshake(v2("client", "game_beta", "ABC234"));
    assert.deepEqual([...clientB.response], [0xA0]);
    assert.deepEqual([...(await hostBJoinNotice)], [0xA1, 1]);

    for (const ws of [clientA.ws, clientB.ws, hostA.ws, hostB.ws]) ws.close();
});

test("V2 enforces maxPlayers including the host", async () => {
    const host = await connectWithHandshake(v2("host", "capacity_test", "DEF234", 2));
    const hostJoinNotice = receive(host.ws);
    const first = await connectWithHandshake(v2("client", "capacity_test", "DEF234"));
    assert.deepEqual([...first.response], [0xA0]);
    assert.deepEqual([...(await hostJoinNotice)], [0xA1, 1]);

    const second = await connectWithHandshake(v2("client", "capacity_test", "DEF234"));
    assert.deepEqual([...second.response], [0xE3]);

    first.ws.close();
    host.ws.close();
    second.ws.close();
});
