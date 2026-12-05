// Experimental FishNet 4.7.2R adapter for the shared V2 WebSocket relay.
// The relay carries all FishNet channels reliably over WebSocket.
// Host mode uses an in-process loopback for the host's local player.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using FishNet.Managing;
using FishNet.Transporting;
using UnityEngine;

namespace MultiGame.Networking.FishNet
{
    [DisallowMultipleComponent]
    [AddComponentMenu("FishNet/Transport/MultiGame Relay (Experimental)")]
    public sealed class MultiGameRelayFishNetTransport : Transport
    {
        [SerializeField] private MultiGameIdentity identity;
        [SerializeField] private string roomCode = "ABC234";

        private readonly ConcurrentQueue<Packet> _toServer = new ConcurrentQueue<Packet>();
        private readonly ConcurrentQueue<Packet> _toClient = new ConcurrentQueue<Packet>();
        private readonly ConcurrentQueue<Action> _mainThreadEvents = new ConcurrentQueue<Action>();
        private readonly HashSet<int> _remoteIds = new HashSet<int>();
        private readonly Dictionary<int, string> _addresses = new Dictionary<int, string>();

        private MultiGameRelayClient _relay;
        private LocalConnectionState _clientState = LocalConnectionState.Stopped;
        private LocalConnectionState _serverState = LocalConnectionState.Stopped;
        private bool _isRelayHost;
        private bool _localHostClient;
        private bool _hostLocalClientRequested;
        private int _maximumClients = 254;

        private struct Packet
        {
            public byte[] Data;
            public byte Channel;
            public int ConnectionId;
            public Packet(byte[] data, byte channel, int connectionId)
            {
                Data = data;
                Channel = channel;
                ConnectionId = connectionId;
            }
        }

        public void SetRoomCode(string value)
        {
            if (!string.IsNullOrWhiteSpace(value) && value.Length == 6)
                roomCode = value.Trim().ToUpperInvariant();
        }

        public override void Initialize(NetworkManager networkManager, int transportIndex)
        {
            base.Initialize(networkManager, transportIndex);
        }

        private void Update()
        {
            _relay?.Pump();
            while (_mainThreadEvents.TryDequeue(out Action action))
                action?.Invoke();
        }

        public override string GetConnectionAddress(int connectionId)
        {
            return _addresses.TryGetValue(connectionId, out string address) ? address : "relay";
        }

        public override event Action<ClientConnectionStateArgs> OnClientConnectionState;
        public override event Action<ServerConnectionStateArgs> OnServerConnectionState;
        public override event Action<RemoteConnectionStateArgs> OnRemoteConnectionState;
        public override event Action<ClientReceivedDataArgs> OnClientReceivedData;
        public override event Action<ServerReceivedDataArgs> OnServerReceivedData;

        public override void HandleClientConnectionState(ClientConnectionStateArgs args) => OnClientConnectionState?.Invoke(args);
        public override void HandleServerConnectionState(ServerConnectionStateArgs args) => OnServerConnectionState?.Invoke(args);
        public override void HandleRemoteConnectionState(RemoteConnectionStateArgs args) => OnRemoteConnectionState?.Invoke(args);
        public override void HandleClientReceivedDataArgs(ClientReceivedDataArgs args) => OnClientReceivedData?.Invoke(args);
        public override void HandleServerReceivedDataArgs(ServerReceivedDataArgs args) => OnServerReceivedData?.Invoke(args);

        public override LocalConnectionState GetConnectionState(bool server) => server ? _serverState : _clientState;

        public override RemoteConnectionState GetConnectionState(int connectionId)
        {
            if (connectionId == 0 && _localHostClient) return RemoteConnectionState.Started;
            return _remoteIds.Contains(connectionId) ? RemoteConnectionState.Started : RemoteConnectionState.Stopped;
        }

        public override bool StartConnection(bool server)
        {
            if (identity == null || !identity.Validate(out string error))
            {
                NetworkManager.LogError("MultiGame Relay: assign a valid MultiGameIdentity. " + (identity == null ? "" : error));
                return false;
            }
            if (string.IsNullOrWhiteSpace(roomCode) || roomCode.Length != 6)
            {
                NetworkManager.LogError("MultiGame Relay: set a six-character room code before starting.");
                return false;
            }

            if (server)
            {
                if (_serverState != LocalConnectionState.Stopped) return false;
                _isRelayHost = true;
                _maximumClients = Mathf.Max(1, identity.MaxPlayers - 1); // Identity max includes the host.
                SetServerState(LocalConnectionState.Starting);
                _relay = new MultiGameRelayClient();
                _relay.MessageReceived += OnRelayMessage;
                _ = ConnectHostAsync();
                return true;
            }

            if (_clientState != LocalConnectionState.Stopped) return false;
            // FishNet Host mode starts the server and client on the same transport.
            // In that case the local client is connected directly to the local server.
            if (_isRelayHost && (_serverState == LocalConnectionState.Started || _serverState == LocalConnectionState.Starting))
            {
                _hostLocalClientRequested = true;
                _localHostClient = true;
                SetClientState(LocalConnectionState.Starting);
                if (_serverState == LocalConnectionState.Started)
                    StartLocalHostClient();
                return true;
            }

            _isRelayHost = false;
            SetClientState(LocalConnectionState.Starting);
            _relay = new MultiGameRelayClient();
            _relay.MessageReceived += OnRelayMessage;
            _ = ConnectClientAsync();
            return true;
        }

        private async Task ConnectHostAsync()
        {
            try
            {
                await _relay.ConnectAsHostAsync(identity.RelayWebSocketUrl, identity.GameId,
                    roomCode, identity.MaxPlayers).ConfigureAwait(false);
                _mainThreadEvents.Enqueue(() =>
                {
                    if (_relay != null && _relay.State == RelayConnectionState.Connected)
                    {
                        SetServerState(LocalConnectionState.Started);
                        if (_hostLocalClientRequested) StartLocalHostClient();
                    }
                    else
                    {
                        _hostLocalClientRequested = false;
                        _localHostClient = false;
                        if (_clientState != LocalConnectionState.Stopped) SetClientState(LocalConnectionState.Stopped);
                        SetServerState(LocalConnectionState.Stopped);
                    }
                });
            }
            catch (Exception ex)
            {
                _mainThreadEvents.Enqueue(() =>
                {
                    NetworkManager.LogError("MultiGame Relay host connection failed: " + ex.Message);
                    _hostLocalClientRequested = false;
                    _localHostClient = false;
                    if (_clientState != LocalConnectionState.Stopped)
                        SetClientState(LocalConnectionState.Stopped);
                    SetServerState(LocalConnectionState.Stopped);
                    _relay?.Dispose();
                    _relay = null;
                });
            }
        }

        private void StartLocalHostClient()
        {
            if (!_hostLocalClientRequested || _clientState == LocalConnectionState.Started) return;
            _hostLocalClientRequested = false;
            HandleRemoteConnectionState(new RemoteConnectionStateArgs(RemoteConnectionState.Started, 0, Index));
            SetClientState(LocalConnectionState.Started);
        }

        private async Task ConnectClientAsync()
        {
            try
            {
                await _relay.ConnectAsClientAsync(identity.RelayWebSocketUrl, identity.GameId,
                    roomCode).ConfigureAwait(false);
                _mainThreadEvents.Enqueue(() =>
                {
                    if (_relay == null) return;
                    SetClientState(_relay.State == RelayConnectionState.Connected
                        ? LocalConnectionState.Started : LocalConnectionState.Stopped);
                });
            }
            catch (Exception ex)
            {
                _mainThreadEvents.Enqueue(() =>
                {
                    NetworkManager.LogError("MultiGame Relay client connection failed: " + ex.Message);
                    SetClientState(LocalConnectionState.Stopped);
                });
            }
        }

        private void OnRelayMessage(RelayServerMessage message)
        {
            switch (message.Type)
            {
                case RelayServerMessageType.ClientJoined:
                    _mainThreadEvents.Enqueue(() =>
                    {
                        if (_remoteIds.Add(message.ClientId))
                        {
                            _addresses[message.ClientId] = "relay";
                            HandleRemoteConnectionState(new RemoteConnectionStateArgs(
                                RemoteConnectionState.Started, message.ClientId, Index));
                        }
                    });
                    break;
                case RelayServerMessageType.ClientLeft:
                    _mainThreadEvents.Enqueue(() => RemoveRemote(message.ClientId));
                    break;
                case RelayServerMessageType.HostDisconnected:
                    _mainThreadEvents.Enqueue(() =>
                    {
                        if (_clientState != LocalConnectionState.Stopped)
                            SetClientState(LocalConnectionState.Stopped);
                        _relay?.Dispose();
                        _relay = null;
                    });
                    break;
                case RelayServerMessageType.Data:
                    if (_isRelayHost)
                        _toServer.Enqueue(new Packet(message.Payload, message.ChannelId, message.ClientId));
                    else
                        _toClient.Enqueue(new Packet(message.Payload, message.ChannelId, -1));
                    break;
                case RelayServerMessageType.Rejected:
                    _mainThreadEvents.Enqueue(() =>
                    {
                        NetworkManager.LogWarning("MultiGame Relay rejected connection. Relay status: " + message.StatusCode);
                        if (_isRelayHost)
                        {
                            foreach (int id in new List<int>(_remoteIds)) RemoveRemote(id);
                            if (_localHostClient)
                            {
                                _localHostClient = false;
                                _hostLocalClientRequested = false;
                                SetClientState(LocalConnectionState.Stopped);
                                HandleRemoteConnectionState(new RemoteConnectionStateArgs(RemoteConnectionState.Stopped, 0, Index));
                            }
                            SetServerState(LocalConnectionState.Stopped);
                        }
                        else SetClientState(LocalConnectionState.Stopped);
                        _relay?.Dispose();
                        _relay = null;
                    });
                    break;
                case RelayServerMessageType.Error:
                    _mainThreadEvents.Enqueue(() =>
                    {
                        if (_isRelayHost)
                        {
                            foreach (int id in new List<int>(_remoteIds)) RemoveRemote(id);
                            if (_localHostClient)
                            {
                                _localHostClient = false;
                                _hostLocalClientRequested = false;
                                SetClientState(LocalConnectionState.Stopped);
                                HandleRemoteConnectionState(new RemoteConnectionStateArgs(RemoteConnectionState.Stopped, 0, Index));
                            }
                            SetServerState(LocalConnectionState.Stopped);
                        }
                        else SetClientState(LocalConnectionState.Stopped);
                        _relay?.Dispose();
                        _relay = null;
                    });
                    break;
            }
        }

        private void RemoveRemote(int connectionId)
        {
            if (_remoteIds.Remove(connectionId))
            {
                _addresses.Remove(connectionId);
                HandleRemoteConnectionState(new RemoteConnectionStateArgs(
                    RemoteConnectionState.Stopped, connectionId, Index));
            }
        }

        private void QueueRemoteState(RemoteConnectionState state, int connectionId)
        {
            _mainThreadEvents.Enqueue(() => HandleRemoteConnectionState(
                new RemoteConnectionStateArgs(state, connectionId, Index)));
        }

        private void SetClientState(LocalConnectionState state)
        {
            _clientState = state;
            HandleClientConnectionState(new ClientConnectionStateArgs(state, Index));
        }

        private void SetServerState(LocalConnectionState state)
        {
            _serverState = state;
            HandleServerConnectionState(new ServerConnectionStateArgs(state, Index));
        }

        public override void SendToServer(byte channelId, ArraySegment<byte> segment)
        {
            byte[] copy = Copy(segment);
            if (_localHostClient)
                _toServer.Enqueue(new Packet(copy, channelId, 0));
            else if (!_isRelayHost && _relay != null)
                _ = SendClientPacketAsync(channelId, copy);
        }

        private async Task SendClientPacketAsync(byte channelId, byte[] payload)
        {
            try { await _relay.SendToHostAsync(channelId, payload).ConfigureAwait(false); }
            catch (Exception ex) { _mainThreadEvents.Enqueue(() => NetworkManager.LogWarning("Relay send failed: " + ex.Message)); }
        }

        public override void SendToClient(byte channelId, ArraySegment<byte> segment, int connectionId)
        {
            byte[] copy = Copy(segment);
            if (connectionId == 0 && _localHostClient)
            {
                _toClient.Enqueue(new Packet(copy, channelId, -1));
                return;
            }
            if (_isRelayHost && _relay != null && connectionId >= 1 && connectionId <= 254)
                _ = SendHostPacketAsync((byte)connectionId, channelId, copy);
        }

        private async Task SendHostPacketAsync(byte clientId, byte channelId, byte[] payload)
        {
            try { await _relay.SendToClientAsync(clientId, channelId, payload).ConfigureAwait(false); }
            catch (Exception ex) { _mainThreadEvents.Enqueue(() => NetworkManager.LogWarning("Relay send failed: " + ex.Message)); }
        }

        private static byte[] Copy(ArraySegment<byte> segment)
        {
            byte[] result = new byte[segment.Count];
            if (segment.Count > 0) Buffer.BlockCopy(segment.Array, segment.Offset, result, 0, segment.Count);
            return result;
        }

        public override void IterateIncoming(bool asServer)
        {
            ConcurrentQueue<Packet> queue = asServer ? _toServer : _toClient;
            int processed = 0;
            while (processed++ < 4096 && queue.TryDequeue(out Packet packet))
            {
                var data = new ArraySegment<byte>(packet.Data);
                if (asServer)
                    HandleServerReceivedDataArgs(new ServerReceivedDataArgs(data, (Channel)packet.Channel, packet.ConnectionId, Index));
                else
                    HandleClientReceivedDataArgs(new ClientReceivedDataArgs(data, (Channel)packet.Channel, Index));
            }
        }

        public override void IterateOutgoing(bool asServer) { }

        public override bool StopConnection(bool server)
        {
            if (server)
            {
                if (_serverState == LocalConnectionState.Stopped) return false;
                SetServerState(LocalConnectionState.Stopping);
                if (_localHostClient)
                {
                    _localHostClient = false;
                    _hostLocalClientRequested = false;
                    SetClientState(LocalConnectionState.Stopped);
                    HandleRemoteConnectionState(new RemoteConnectionStateArgs(RemoteConnectionState.Stopped, 0, Index));
                }
                foreach (int id in new List<int>(_remoteIds)) RemoveRemote(id);
                _relay?.Dispose();
                _relay = null;
                _isRelayHost = false;
                SetServerState(LocalConnectionState.Stopped);
                return true;
            }

            if (_clientState == LocalConnectionState.Stopped) return false;
            SetClientState(LocalConnectionState.Stopping);
            if (_localHostClient)
            {
                _localHostClient = false;
                _hostLocalClientRequested = false;
                QueueRemoteState(RemoteConnectionState.Stopped, 0);
            }
            else
            {
                _relay?.Dispose();
                _relay = null;
            }
            SetClientState(LocalConnectionState.Stopped);
            return true;
        }

        public override bool StopConnection(int connectionId, bool immediately)
        {
            if (!_isRelayHost || _relay == null || !_remoteIds.Contains(connectionId)) return false;
            // The current relay protocol has no host-issued kick command.
            NetworkManager.LogWarning("Remote kick is not supported by the current relay protocol.");
            return false;
        }

        public override void Shutdown()
        {
            StopConnection(false);
            StopConnection(true);
        }

        public override int GetMTU(byte channel) => 16 * 1024;
        public override int GetMaximumClients() => _maximumClients;
        public override void SetMaximumClients(int value) => _maximumClients = Mathf.Clamp(value, 1, 254);

        private void OnDestroy()
        {
            Shutdown();
        }
    }
}
