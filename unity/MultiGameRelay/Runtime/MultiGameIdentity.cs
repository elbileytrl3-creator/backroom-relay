using UnityEngine;

namespace MultiGame.Networking
{
    /// <summary>
    /// Per-game settings for the shared multiplayer package.
    /// Create one asset per game; never hard-code game identity in lobby UI scripts.
    /// </summary>
    [CreateAssetMenu(fileName = "MultiGameIdentity", menuName = "MultiGame/Identity", order = 10)]
    public sealed class MultiGameIdentity : ScriptableObject
    {
        [Header("Game identity")]
        [SerializeField] private string gameId = "my-game";
        [SerializeField] private string displayName = "My Game";

        [Header("Relay")]
        [SerializeField] private string relayWebSocketUrl = "wss://your-relay-host";
        [SerializeField, Range(2, 255)] private int maxPlayers = 4;

        [Header("Steam")]
        [Tooltip("Use 480 (Spacewar) for shared development testing. Set the game's own Steam App ID for its release build.")]
        [SerializeField] private uint steamAppId = 480;

        [Header("Optional modules")]
        [SerializeField] private bool enableVoiceChat = true;
        [SerializeField] private bool enableSaveSlots;

        public string GameId => gameId;
        public string DisplayName => displayName;
        public string RelayWebSocketUrl => relayWebSocketUrl;
        public byte MaxPlayers => (byte)Mathf.Clamp(maxPlayers, 2, 255);
        public uint SteamAppId => steamAppId;
        public bool EnableVoiceChat => enableVoiceChat;
        public bool EnableSaveSlots => enableSaveSlots;

#if UNITY_EDITOR
        private void OnValidate()
        {
            gameId = (gameId ?? string.Empty).Trim().ToLowerInvariant();
            displayName = (displayName ?? string.Empty).Trim();
            relayWebSocketUrl = (relayWebSocketUrl ?? string.Empty).Trim();
            maxPlayers = Mathf.Clamp(maxPlayers, 2, 255);
        }
#endif

        public bool Validate(out string error)
        {
            if (string.IsNullOrWhiteSpace(gameId) || gameId.Length > 48)
            {
                error = "Game ID must contain 1 to 48 characters.";
                return false;
            }

            foreach (char c in gameId)
            {
                bool valid = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '-';
                if (!valid)
                {
                    error = "Game ID may only contain lowercase letters, numbers, '_' and '-'.";
                    return false;
                }
            }

            if (string.IsNullOrWhiteSpace(displayName))
            {
                error = "Display name is required.";
                return false;
            }

            if (!System.Uri.TryCreate(relayWebSocketUrl, System.UriKind.Absolute, out var uri) ||
                (uri.Scheme != "ws" && uri.Scheme != "wss"))
            {
                error = "Relay URL must use ws:// or wss://.";
                return false;
            }

            if (maxPlayers < 2 || maxPlayers > 255)
            {
                error = "Max players must be between 2 and 255.";
                return false;
            }

            error = null;
            return true;
        }
    }
}
