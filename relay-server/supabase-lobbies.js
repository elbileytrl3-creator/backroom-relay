"use strict";

// HTTP lobby API used by new Unity games. Legacy Backrooms clients keep using
// their existing Supabase integration until they are explicitly migrated.
// Required Render environment variables:
//   SUPABASE_URL
//   SUPABASE_SERVICE_ROLE_KEY  (server only; NEVER put this in Unity or Git)
const crypto = require("crypto");

const CODE_RE = /^[A-HJ-NP-Z2-9]{6}$/;
const GAME_ID_RE = /^[a-z0-9][a-z0-9_-]{0,47}$/;
const MAX_BODY = 16 * 1024;

function json(res, status, body) {
    res.writeHead(status, {
        "Content-Type": "application/json; charset=utf-8",
        "Cache-Control": "no-store",
        "Access-Control-Allow-Origin": "*",
        "Access-Control-Allow-Methods": "GET,POST,OPTIONS",
        "Access-Control-Allow-Headers": "Content-Type"
    });
    res.end(JSON.stringify(body));
}

function readBody(req) {
    return new Promise((resolve, reject) => {
        let data = "";
        req.on("data", chunk => {
            data += chunk;
            if (data.length > MAX_BODY) {
                reject(new Error("BODY_TOO_LARGE"));
                req.destroy();
            }
        });
        req.on("end", () => {
            try { resolve(data ? JSON.parse(data) : {}); }
            catch { reject(new Error("INVALID_JSON")); }
        });
        req.on("error", reject);
    });
}

function validGameId(value) {
    return typeof value === "string" && GAME_ID_RE.test(value);
}
function validCode(value) {
    return typeof value === "string" && CODE_RE.test(value);
}

function createLobbyApi(options = {}) {
    const supabaseUrl = options.supabaseUrl || process.env.SUPABASE_URL;
    const serviceKey = options.serviceKey || process.env.SUPABASE_SERVICE_ROLE_KEY;
    const fetchImpl = options.fetch || global.fetch;
    const now = options.now || (() => new Date());
    const requestWindows = new Map();

    function allowRequest(req, route) {
        const forwarded = req.headers && req.headers["x-forwarded-for"];
        const ip = (typeof forwarded === "string" ? forwarded.split(",")[0].trim() : "unknown");
        const key = ip + ":" + route;
        const current = Date.now();
        const windowMs = route === "create" ? 5 * 60 * 1000 : 60 * 1000;
        const limit = route === "create" ? 8 : 120;
        let entry = requestWindows.get(key);
        if (!entry || current - entry.start >= windowMs) entry = { start: current, count: 0 };
        entry.count++;
        requestWindows.set(key, entry);
        return entry.count <= limit;
    }

    function hashHostToken(token) {
        return crypto.createHash("sha256").update(token).digest("hex");
    }

    async function db(path, init = {}) {
        if (!supabaseUrl || !serviceKey) throw new Error("SUPABASE_SERVER_CONFIG_MISSING");
        const response = await fetchImpl(supabaseUrl.replace(/\/$/, "") + "/rest/v1/" + path, {
            ...init,
            headers: {
                apikey: serviceKey,
                Authorization: "Bearer " + serviceKey,
                "Content-Type": "application/json",
                Prefer: init.prefer || "return=representation",
                ...(init.headers || {})
            }
        });
        const raw = await response.text();
        let data = null;
        try { data = raw ? JSON.parse(raw) : null; } catch {}
        if (!response.ok) {
            const error = new Error("SUPABASE_HTTP_" + response.status);
            error.status = response.status;
            error.details = data;
            throw error;
        }
        return data;
    }

    async function handle(req, res, url) {
        if (req.method === "OPTIONS") return json(res, 204, {});
        const route = url.pathname;
        const rateKey = route.endsWith("/create") ? "create" : "general";
        if (!allowRequest(req, rateKey)) return json(res, 429, { error: "rate_limited" });
        try {
            if (req.method === "GET" && route === "/api/lobbies") {
                const gameId = url.searchParams.get("game_id");
                if (!validGameId(gameId)) return json(res, 400, { error: "invalid_game_id" });
                const rows = await db("lobbies?select=join_code,game_id,game_name,room_name,max_players,current_players,is_private,is_public,language,use_mic,is_started,last_ping&game_id=eq." +
                    encodeURIComponent(gameId) + "&is_public=eq.true&is_started=eq.false&order=last_ping.desc&limit=100");
                return json(res, 200, { lobbies: rows || [] });
            }

            if (req.method !== "POST") return json(res, 404, { error: "not_found" });
            const body = await readBody(req);
            const gameId = body.game_id;
            if (!validGameId(gameId)) return json(res, 400, { error: "invalid_game_id" });

            if (route === "/api/lobbies/create") {
                if (!validCode(body.join_code)) return json(res, 400, { error: "invalid_join_code" });
                const maxPlayers = Number(body.max_players);
                if (!Number.isInteger(maxPlayers) || maxPlayers < 2 || maxPlayers > 255)
                    return json(res, 400, { error: "invalid_max_players" });
                const hostToken = crypto.randomBytes(32).toString("hex");
                const row = {
                    game_id: gameId,
                    host_token_hash: hashHostToken(hostToken),
                    game_name: String(body.game_name || gameId).slice(0, 80),
                    join_code: body.join_code,
                    room_name: String(body.room_name || "Partie").slice(0, 80),
                    max_players: maxPlayers,
                    current_players: 1,
                    is_private: !!body.is_private,
                    is_public: body.is_public === undefined ? !body.is_private : !!body.is_public,
                    language: String(body.language || "fr").slice(0, 12),
                    use_mic: !!body.use_mic,
                    is_started: false,
                    last_ping: now().toISOString()
                };
                const created = await db("lobbies", { method: "POST", body: JSON.stringify(row) });
                const lobby = Array.isArray(created) ? created[0] : created;
                if (lobby) delete lobby.host_token_hash;
                return json(res, 201, { lobby, host_token: hostToken });
            }

            if (route === "/api/lobbies/heartbeat" || route === "/api/lobbies/delete") {
                if (!validCode(body.join_code)) return json(res, 400, { error: "invalid_join_code" });
                if (typeof body.host_token !== "string" || body.host_token.length !== 64)
                    return json(res, 401, { error: "host_token_required" });
                const authRows = await db("lobbies?select=host_token_hash&game_id=eq." + encodeURIComponent(gameId) +
                    "&join_code=eq." + encodeURIComponent(body.join_code) + "&limit=1");
                const storedHash = authRows && authRows[0] && authRows[0].host_token_hash;
                const suppliedHash = hashHostToken(body.host_token);
                if (typeof storedHash !== "string" || storedHash.length !== suppliedHash.length ||
                    !crypto.timingSafeEqual(Buffer.from(storedHash), Buffer.from(suppliedHash)))
                    return json(res, 403, { error: "invalid_host_token" });
            }

            if (route === "/api/lobbies/heartbeat") {
                if (!validCode(body.join_code)) return json(res, 400, { error: "invalid_join_code" });
                const patch = { last_ping: now().toISOString() };
                if (body.current_players !== undefined) {
                    const count = Number(body.current_players);
                    if (!Number.isInteger(count) || count < 1 || count > 255)
                        return json(res, 400, { error: "invalid_current_players" });
                    patch.current_players = count;
                }
                if (body.is_started !== undefined) patch.is_started = !!body.is_started;
                const rows = await db("lobbies?game_id=eq." + encodeURIComponent(gameId) +
                    "&join_code=eq." + encodeURIComponent(body.join_code), {
                    method: "PATCH", body: JSON.stringify(patch)
                });
                return json(res, 200, { updated: Array.isArray(rows) ? rows.length : 0 });
            }

            if (route === "/api/lobbies/delete") {
                const rows = await db("lobbies?game_id=eq." + encodeURIComponent(gameId) +
                    "&join_code=eq." + encodeURIComponent(body.join_code), { method: "DELETE" });
                return json(res, 200, { deleted: Array.isArray(rows) ? rows.length : 0 });
            }

            if (route === "/api/lobbies/join") {
                if (!validCode(body.join_code)) return json(res, 400, { error: "invalid_join_code" });
                const rows = await db("lobbies?select=join_code,game_id,game_name,room_name,max_players,current_players,is_private,is_public,language,use_mic,is_started,last_ping&game_id=eq." +
                    encodeURIComponent(gameId) + "&join_code=eq." + encodeURIComponent(body.join_code) + "&limit=1");
                if (!rows || !rows.length) return json(res, 404, { error: "lobby_not_found" });
                const lobby = rows[0];
                if (lobby.is_started) return json(res, 409, { error: "lobby_started" });
                if (Number(lobby.current_players) >= Number(lobby.max_players))
                    return json(res, 409, { error: "lobby_full" });
                return json(res, 200, { lobby });
            }

            return json(res, 404, { error: "not_found" });
        } catch (error) {
            if (error.message === "BODY_TOO_LARGE") return json(res, 413, { error: "body_too_large" });
            if (error.message === "INVALID_JSON") return json(res, 400, { error: "invalid_json" });
            if (error.message === "SUPABASE_SERVER_CONFIG_MISSING")
                return json(res, 503, { error: "lobby_api_not_configured" });
            if (error.status === 409) return json(res, 409, { error: "lobby_conflict" });
            console.error("[Lobby API]", error.message, error.details || "");
            return json(res, 502, { error: "lobby_backend_error" });
        }
    }

    return { handle };
}

module.exports = { createLobbyApi };
