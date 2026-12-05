// Backrooms Relay — dual protocol (legacy V1 + isolated multigame V2).
// V1 is intentionally preserved for the existing Backrooms build.
// V2 scopes every room by gameId and enforces the host-declared player limit.
"use strict";
const http = require("http");
const WebSocket = require("ws");
const { createLobbyApi } = require("./supabase-lobbies");
const PORT = Number(process.env.PORT || 8080);
const MAX_GAME_ID_BYTES = 48;
const MAX_PLAYERS = 255;
const ROOM_CODE_RE = /^[A-HJ-NP-Z2-9]{6}$/;
const GAME_ID_RE = /^[a-z0-9][a-z0-9_-]*$/;

function sendByte(ws, value) {
    if (ws.readyState === WebSocket.OPEN) ws.send(Buffer.from([value]));
}

function allocateClientId(room) {
    for (let attempt = 0; attempt < 254; attempt++) {
        const candidate = room.nextId;
        room.nextId = room.nextId >= 254 ? 1 : room.nextId + 1;
        if (!room.clients.has(candidate)) return candidate;
    }
    return null;
}

function parseHandshake(buf) {
    if (!Buffer.isBuffer(buf) || buf.length < 1) return null;
    const type = buf[0];

    // V1: [0x01 host | 0x02 client][6 ASCII room-code bytes]
    if (type === 0x01 || type === 0x02) {
        if (buf.length !== 7) return { error: 0xE2 };
        const code = buf.subarray(1, 7).toString("ascii");
        if (!ROOM_CODE_RE.test(code)) return { error: 0xE2 };
        return { version: 1, role: type === 0x01 ? "host" : "client",
            gameId: null, code, maxPlayers: MAX_PLAYERS };
    }

    // V2 host: [0x11][gameIdLength][gameId ASCII][roomCode:6][maxPlayers]
    // V2 join: [0x12][gameIdLength][gameId ASCII][roomCode:6]
    if (type === 0x11 || type === 0x12) {
        if (buf.length < 2) return { error: 0xE2 };
        const gameIdLength = buf[1];
        const role = type === 0x11 ? "host" : "client";
        const expectedLength = 2 + gameIdLength + 6 + (role === "host" ? 1 : 0);
        if (gameIdLength < 1 || gameIdLength > MAX_GAME_ID_BYTES || buf.length !== expectedLength)
            return { error: 0xE2 };

        const idBytes = buf.subarray(2, 2 + gameIdLength);
        for (const byte of idBytes) {
            const valid = (byte >= 0x61 && byte <= 0x7A) ||
                (byte >= 0x30 && byte <= 0x39) || byte === 0x5F || byte === 0x2D;
            if (!valid) return { error: 0xE2 };
        }
        const gameId = idBytes.toString("ascii");
        if (!GAME_ID_RE.test(gameId)) return { error: 0xE2 };

        const codeOffset = 2 + gameIdLength;
        const code = buf.subarray(codeOffset, codeOffset + 6).toString("ascii");
        if (!ROOM_CODE_RE.test(code)) return { error: 0xE2 };

        let maxPlayers = MAX_PLAYERS;
        if (role === "host") {
            maxPlayers = buf[codeOffset + 6];
            if (maxPlayers < 2 || maxPlayers > MAX_PLAYERS) return { error: 0xE2 };
        }
        return { version: 2, role, gameId, code, maxPlayers };
    }
    return { error: 0xE2 };
}

function createRelayServer(options = {}) {
    const logger = options.logger || console;
    const rooms = new Map();
    const lobbyApi = options.lobbyApi || createLobbyApi(options.supabase || {});

    const httpServer = http.createServer((req, res) => {
        const requestUrl = new URL(req.url, "http://localhost");
        if (requestUrl.pathname.startsWith("/api/lobbies")) {
            void lobbyApi.handle(req, res, requestUrl);
            return;
        }
        if (requestUrl.pathname === "/health") {
            res.writeHead(200, { "Content-Type": "application/json; charset=utf-8" });
            res.end(JSON.stringify({ ok: true, activeRooms: rooms.size, protocols: [1, 2], lobbyApiConfigured: !!(process.env.SUPABASE_URL && process.env.SUPABASE_SERVICE_ROLE_KEY) }));
            return;
        }
        // Preserve the existing Render root health-check response.
        res.writeHead(200, { "Content-Type": "text/plain; charset=utf-8" });
        res.end("Backrooms Relay OK — " + rooms.size + " salon(s) actif(s)");
    });

    const wss = new WebSocket.Server({
        server: httpServer,
        maxPayload: 16 * 1024 * 1024,
        perMessageDeflate: false
    });

    wss.on("connection", ws => {
        ws._handshakeComplete = false;
        ws._roomKey = null;
        ws._isHost = false;
        ws._id = null;

        ws.on("message", raw => {
            const buf = Buffer.isBuffer(raw) ? raw : Buffer.from(raw);
            if (buf.length < 1 || ws._rejected) return;

            if (!ws._handshakeComplete) {
                const handshake = parseHandshake(buf);
                if (!handshake || handshake.error) {
                    ws._rejected = true;
                    sendByte(ws, handshake?.error || 0xE2);
                    return;
                }

                const roomKey = handshake.version === 1
                    ? "legacy:" + handshake.code
                    : "game:" + handshake.gameId + ":" + handshake.code;

                if (handshake.role === "host") {
                    if (rooms.has(roomKey)) {
                        ws._rejected = true;
                        sendByte(ws, 0xE1);
                        return;
                    }
                    const room = {
                        host: ws, clients: new Map(), nextId: 1,
                        protocolVersion: handshake.version, gameId: handshake.gameId,
                        code: handshake.code, maxPlayers: handshake.maxPlayers
                    };
                    rooms.set(roomKey, room);
                    ws._handshakeComplete = true;
                    ws._isHost = true;
                    ws._roomKey = roomKey;
                    sendByte(ws, 0xA0);
                    logger.log("[+] Salon " + (handshake.gameId ? handshake.gameId + "/" : "") + handshake.code);
                    return;
                }

                const room = rooms.get(roomKey);
                if (!room) {
                    ws._rejected = true;
                    sendByte(ws, 0xE2);
                    return;
                }
                // maxPlayers includes the host.
                if (room.clients.size + 1 >= room.maxPlayers) {
                    ws._rejected = true;
                    sendByte(ws, 0xE3);
                    return;
                }

                const id = allocateClientId(room);
                if (id === null) {
                    ws._rejected = true;
                    sendByte(ws, 0xE3);
                    return;
                }
                ws._handshakeComplete = true;
                ws._isHost = false;
                ws._roomKey = roomKey;
                ws._id = id;
                room.clients.set(id, ws);
                sendByte(ws, 0xA0);
                if (room.host.readyState === WebSocket.OPEN)
                    room.host.send(Buffer.from([0xA1, id]));
                logger.log("[+] Client " + id + " → " + (handshake.gameId ? handshake.gameId + "/" : "") + handshake.code);
                return;
            }

            const room = rooms.get(ws._roomKey);
            if (!room) return;

            if (buf[0] === 0x03) { // HOST -> CLIENT
                if (!ws._isHost || buf.length < 2) return;
                const target = room.clients.get(buf[1]);
                if (target?.readyState === WebSocket.OPEN) {
                    const forwarded = Buffer.allocUnsafe(buf.length - 1);
                    forwarded[0] = 0xA3;
                    buf.copy(forwarded, 1, 2);
                    target.send(forwarded);
                }
            } else if (buf[0] === 0x04) { // CLIENT -> HOST
                if (ws._isHost || ws._id === null || room.host.readyState !== WebSocket.OPEN) return;
                const forwarded = Buffer.allocUnsafe(buf.length + 1);
                forwarded[0] = 0xA3;
                forwarded[1] = ws._id;
                buf.copy(forwarded, 2, 1);
                room.host.send(forwarded);
            }
        });

        ws.on("close", () => {
            if (!ws._roomKey) return;
            const room = rooms.get(ws._roomKey);
            if (!room) return;
            if (ws._isHost) {
                for (const client of room.clients.values()) {
                    if (client.readyState === WebSocket.OPEN)
                        client.send(Buffer.from([0xA2, 0xFF]));
                }
                rooms.delete(ws._roomKey);
                logger.log("[-] Salon fermé : " + ws._roomKey);
            } else if (ws._id !== null) {
                room.clients.delete(ws._id);
                if (room.host.readyState === WebSocket.OPEN)
                    room.host.send(Buffer.from([0xA2, ws._id]));
            }
        });
        ws.on("error", err => logger.error("[!]", err.message));
    });

    // Remove half-open sockets so abandoned connections do not hold player slots.
    const heartbeat = setInterval(() => {
        for (const ws of wss.clients) {
            if (ws.isAlive === false) {
                ws.terminate();
                continue;
            }
            ws.isAlive = false;
            ws.ping();
        }
    }, 30000);
    heartbeat.unref?.();
    wss.on("connection", ws => {
        ws.isAlive = true;
        ws.on("pong", () => { ws.isAlive = true; });
    });
    httpServer.on("close", () => clearInterval(heartbeat));

    return { httpServer, wss, rooms };
}

if (require.main === module) {
    const relay = createRelayServer();
    relay.httpServer.listen(PORT, () => {
        console.log("Relay démarré sur le port " + PORT + " (protocoles V1 + V2)");
    });
}
module.exports = { createRelayServer, parseHandshake };
