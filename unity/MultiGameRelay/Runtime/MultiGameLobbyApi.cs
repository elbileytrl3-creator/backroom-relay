// Unity-side HTTP client for the shared Supabase-backed lobby API.
// The Supabase service-role key stays on Render and is never shipped in the game.
using System;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

namespace MultiGame.Networking
{
    [Serializable]
    public sealed class MultiGameLobby
    {
        public string join_code;
        public string game_id;
        public string game_name;
        public string room_name;
        public int max_players;
        public int current_players;
        public bool is_private;
        public bool is_public;
        public string language;
        public bool use_mic;
        public bool is_started;
        public string last_ping;
    }

    [Serializable] internal sealed class LobbyListResponse { public MultiGameLobby[] lobbies; }
    [Serializable] internal sealed class LobbyResponse { public MultiGameLobby lobby; }
    [Serializable] internal sealed class LobbyCreateResponse { public MultiGameLobby lobby; public string host_token; }
    [Serializable] internal sealed class LobbyHeartbeatResponse { public int updated; }
    [Serializable] internal sealed class LobbyDeleteResponse { public int deleted; }

    [Serializable]
    internal sealed class LobbyCreateRequest
    {
        public string game_id, game_name, join_code, room_name, language;
        public int max_players;
        public bool is_private, is_public, use_mic;
    }

    [Serializable]
    internal sealed class LobbyCodeRequest
    {
        public string game_id, join_code;
    }

    [Serializable]
    internal sealed class LobbyHostRequest
    {
        public string game_id, join_code, host_token;
        public int current_players;
        public bool is_started;
    }

    /// <summary>
    /// Talks to Render's /api/lobbies endpoints. Host token is kept in memory only.
    /// Create the room through this API before starting the FishNet relay host.
    /// </summary>
    public sealed class MultiGameLobbyApi
    {
        private readonly MultiGameIdentity _identity;
        private string _hostToken;

        public string HostToken => _hostToken;
        public string ApiBaseUrl { get; }

        public static string GenerateRoomCode()
        {
            const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
            char[] code = new char[6];
            for (int i = 0; i < code.Length; i++)
                code[i] = alphabet[UnityEngine.Random.Range(0, alphabet.Length)];
            return new string(code);
        }

        public MultiGameLobbyApi(MultiGameIdentity identity)
        {
            _identity = identity != null ? identity : throw new ArgumentNullException(nameof(identity));
            string relay = identity.RelayWebSocketUrl.TrimEnd('/');
            if (relay.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
                ApiBaseUrl = "https://" + relay.Substring(6);
            else if (relay.StartsWith("ws://", StringComparison.OrdinalIgnoreCase))
                ApiBaseUrl = "http://" + relay.Substring(5);
            else
                throw new ArgumentException("Relay URL must use ws:// or wss://.");
        }

        public async Task<MultiGameLobby[]> ListPublicLobbiesAsync()
        {
            string url = ApiBaseUrl + "/api/lobbies?game_id=" + Uri.EscapeDataString(_identity.GameId);
            string json = await GetAsync(url);
            LobbyListResponse response = JsonUtility.FromJson<LobbyListResponse>(json);
            return response != null && response.lobbies != null ? response.lobbies : Array.Empty<MultiGameLobby>();
        }

        public async Task<MultiGameLobby> CreateLobbyAsync(string roomCode, string roomName,
            bool isPrivate, bool useMic, string language = "fr")
        {
            var body = new LobbyCreateRequest
            {
                game_id = _identity.GameId,
                game_name = _identity.DisplayName,
                join_code = NormalizeCode(roomCode),
                room_name = string.IsNullOrWhiteSpace(roomName) ? "Partie" : roomName.Trim(),
                max_players = _identity.MaxPlayers,
                is_private = isPrivate,
                is_public = !isPrivate,
                use_mic = useMic,
                language = string.IsNullOrWhiteSpace(language) ? "fr" : language
            };

            string json = await PostAsync("/api/lobbies/create", JsonUtility.ToJson(body));
            LobbyCreateResponse response = JsonUtility.FromJson<LobbyCreateResponse>(json);
            if (response == null || response.lobby == null || string.IsNullOrEmpty(response.host_token))
                throw new InvalidOperationException("Lobby API returned an incomplete create response.");
            _hostToken = response.host_token;
            return response.lobby;
        }

        public async Task<MultiGameLobby> JoinLobbyAsync(string roomCode)
        {
            var body = new LobbyCodeRequest
            {
                game_id = _identity.GameId,
                join_code = NormalizeCode(roomCode)
            };
            string json = await PostAsync("/api/lobbies/join", JsonUtility.ToJson(body));
            LobbyResponse response = JsonUtility.FromJson<LobbyResponse>(json);
            if (response == null || response.lobby == null)
                throw new InvalidOperationException("Lobby API returned an incomplete join response.");
            return response.lobby;
        }

        public async Task HeartbeatAsync(string roomCode, int currentPlayers, bool isStarted)
        {
            EnsureHostToken();
            var body = new LobbyHostRequest
            {
                game_id = _identity.GameId,
                join_code = NormalizeCode(roomCode),
                host_token = _hostToken,
                current_players = Mathf.Clamp(currentPlayers, 1, _identity.MaxPlayers),
                is_started = isStarted
            };
            await PostAsync("/api/lobbies/heartbeat", JsonUtility.ToJson(body));
        }

        public async Task DeleteLobbyAsync(string roomCode)
        {
            EnsureHostToken();
            var body = new LobbyCodeRequestWithToken
            {
                game_id = _identity.GameId,
                join_code = NormalizeCode(roomCode),
                host_token = _hostToken
            };
            await PostAsync("/api/lobbies/delete", JsonUtility.ToJson(body));
            _hostToken = null;
        }

        [Serializable]
        private sealed class LobbyCodeRequestWithToken
        {
            public string game_id, join_code, host_token;
        }

        private void EnsureHostToken()
        {
            if (string.IsNullOrEmpty(_hostToken))
                throw new InvalidOperationException("This client did not create the lobby and has no host token.");
        }

        private static string NormalizeCode(string value)
        {
            string code = (value ?? string.Empty).Trim().ToUpperInvariant();
            if (code.Length != 6)
                throw new ArgumentException("Room code must contain exactly six characters.", nameof(value));
            const string allowed = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
            foreach (char c in code)
                if (allowed.IndexOf(c) < 0)
                    throw new ArgumentException("Room code contains an unsupported character.", nameof(value));
            return code;
        }

        private async Task<string> GetAsync(string url)
        {
            using (var request = UnityWebRequest.Get(url))
            {
                request.downloadHandler = new DownloadHandlerBuffer();
                return await SendAsync(request);
            }
        }

        private async Task<string> PostAsync(string path, string json)
        {
            using (var request = new UnityWebRequest(ApiBaseUrl + path, "POST"))
            {
                request.uploadHandler = new UploadHandlerRaw(System.Text.Encoding.UTF8.GetBytes(json));
                request.downloadHandler = new DownloadHandlerBuffer();
                request.SetRequestHeader("Content-Type", "application/json");
                return await SendAsync(request);
            }
        }

        private static async Task<string> SendAsync(UnityWebRequest request)
        {
            var completion = new TaskCompletionSource<bool>();
            UnityWebRequestAsyncOperation operation = request.SendWebRequest();
            operation.completed += _ => completion.TrySetResult(true);
            if (!operation.isDone)
                await completion.Task;

            if (request.result != UnityWebRequest.Result.Success)
            {
                string detail = request.downloadHandler != null ? request.downloadHandler.text : string.Empty;
                throw new InvalidOperationException("Lobby API HTTP " + request.responseCode +
                    " (" + request.error + ")" + (string.IsNullOrEmpty(detail) ? "" : ": " + detail));
            }
            return request.downloadHandler != null ? request.downloadHandler.text : string.Empty;
        }
    }
}
