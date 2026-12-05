using System;
using System.Collections;
using System.Threading.Tasks;
using FishNet.Managing;
using UnityEngine;

namespace MultiGame.Networking
{
    /// <summary>
    /// Optional high-level coordinator for the shared lobby API and FishNet transport.
    /// Attach to a persistent multiplayer manager object and wire your UI to these methods.
    /// </summary>
    public sealed class MultiGameSessionController : MonoBehaviour
    {
        [SerializeField] private NetworkManager networkManager;
        [SerializeField] private MultiGameIdentity identity;
        [SerializeField] private FishNet.MultiGameRelayFishNetTransport relayTransport;
        [SerializeField, Min(5f)] private float heartbeatInterval = 15f;

        private MultiGameLobbyApi _lobbyApi;
        private Coroutine _heartbeatRoutine;
        private string _roomCode;
        private bool _isHosting;
        private bool _isStarted;

        public MultiGameLobby CurrentLobby { get; private set; }
        public bool IsHosting => _isHosting;
        public string RoomCode => _roomCode;

        private void Awake()
        {
            if (identity != null)
                _lobbyApi = new MultiGameLobbyApi(identity);
        }

        public async Task<MultiGameLobby> CreateAndHostAsync(string roomCode, string roomName,
            bool isPrivate, bool useMic, string language = "fr")
        {
            ValidateReferences();
            if (_isHosting || networkManager.ServerManager.Started || networkManager.ClientManager.Started)
                throw new InvalidOperationException("This instance already has an active network connection.");

            string requestedCode = string.IsNullOrWhiteSpace(roomCode)
                ? MultiGameLobbyApi.GenerateRoomCode()
                : roomCode;
            MultiGameLobby lobby = await _lobbyApi.CreateLobbyAsync(
                requestedCode, roomName, isPrivate, useMic, language);

            _roomCode = lobby.join_code;
            CurrentLobby = lobby;
            relayTransport.SetRoomCode(_roomCode);

            bool serverStarted = networkManager.ServerManager.StartConnection();
            if (!serverStarted)
            {
                await TryDeleteCreatedLobbyAsync();
                throw new InvalidOperationException("FishNet refused to start the server transport.");
            }

            // FishNet Host mode starts its local client after the server transport.
            bool clientStarted = networkManager.ClientManager.StartConnection();
            if (!clientStarted)
            {
                networkManager.ServerManager.StopConnection();
                await TryDeleteCreatedLobbyAsync();
                throw new InvalidOperationException("FishNet refused to start the host's local client.");
            }

            _isHosting = true;
            _isStarted = false;
            _heartbeatRoutine = StartCoroutine(HeartbeatLoop());
            return lobby;
        }

        public async Task<MultiGameLobby> JoinAsync(string roomCode)
        {
            ValidateReferences();
            if (networkManager.ClientManager.Started || networkManager.ServerManager.Started)
                throw new InvalidOperationException("A network connection is already active.");

            MultiGameLobby lobby = await _lobbyApi.JoinLobbyAsync(roomCode);
            _roomCode = lobby.join_code;
            CurrentLobby = lobby;
            relayTransport.SetRoomCode(_roomCode);

            if (!networkManager.ClientManager.StartConnection())
            {
                _roomCode = null;
                CurrentLobby = null;
                throw new InvalidOperationException("FishNet refused to start the client transport.");
            }

            _isHosting = false;
            _isStarted = false;
            return lobby;
        }

        public void SetGameStarted(bool started)
        {
            _isStarted = started;
        }

        public async Task LeaveAsync()
        {
            if (_heartbeatRoutine != null)
            {
                StopCoroutine(_heartbeatRoutine);
                _heartbeatRoutine = null;
            }

            Exception deleteError = null;
            if (_isHosting && _lobbyApi != null && !string.IsNullOrEmpty(_roomCode))
            {
                try { await _lobbyApi.DeleteLobbyAsync(_roomCode); }
                catch (Exception ex) { deleteError = ex; }
                networkManager.ServerManager.StopConnection();
            }
            else if (networkManager != null && networkManager.ClientManager.Started)
            {
                networkManager.ClientManager.StopConnection();
            }

            _isHosting = false;
            _isStarted = false;
            _roomCode = null;
            CurrentLobby = null;

            if (deleteError != null)
                throw new InvalidOperationException("Network stopped, but the lobby row could not be deleted: " + deleteError.Message, deleteError);
        }

        private IEnumerator HeartbeatLoop()
        {
            var wait = new WaitForSecondsRealtime(Mathf.Max(5f, heartbeatInterval));
            while (_isHosting && !string.IsNullOrEmpty(_roomCode))
            {
                yield return wait;
                if (!_isHosting) yield break;

                Task heartbeat = _lobbyApi.HeartbeatAsync(_roomCode, GetCurrentPlayerCount(), _isStarted);
                while (!heartbeat.IsCompleted)
                    yield return null;

                if (heartbeat.IsFaulted)
                    Debug.LogWarning("[MultiGame] Lobby heartbeat failed: " + heartbeat.Exception);
            }
        }

        private int GetCurrentPlayerCount()
        {
            if (networkManager == null || networkManager.ServerManager == null)
                return 1;
            // FishNet's server client collection includes the local host client.
            return Mathf.Max(1, networkManager.ServerManager.Clients.Count);
        }

        private async Task TryDeleteCreatedLobbyAsync()
        {
            try
            {
                if (_lobbyApi != null && !string.IsNullOrEmpty(_roomCode))
                    await _lobbyApi.DeleteLobbyAsync(_roomCode);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[MultiGame] Could not roll back lobby creation: " + ex.Message);
            }
            _roomCode = null;
            CurrentLobby = null;
        }

        private void ValidateReferences()
        {
            if (networkManager == null || identity == null || relayTransport == null || _lobbyApi == null)
                throw new InvalidOperationException("Assign NetworkManager, MultiGameIdentity and MultiGameRelayFishNetTransport in the Inspector.");
        }

        private void OnDestroy()
        {
            _isHosting = false;
            if (_heartbeatRoutine != null)
                StopCoroutine(_heartbeatRoutine);
        }
    }
}
