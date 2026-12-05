// MultiGameRelayClient.cs
// Unity 6 / .NET Standard 2.1
// Raw WebSocket client for Backrooms Relay protocol V2.
// This is deliberately independent from FishNet so it can be tested before
// binding it to a FishNet Transport in the next integration step.

using System;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MultiGame.Networking
{
    public enum RelayConnectionState
    {
        Disconnected,
        Connecting,
        Connected,
        Closing,
        Faulted
    }

    public enum RelayServerMessageType
    {
        Connected,
        ClientJoined,
        ClientLeft,
        HostDisconnected,
        Data,
        Rejected,
        Error
    }

    public sealed class RelayServerMessage
    {
        public RelayServerMessageType Type { get; }
        public byte ClientId { get; }
        public byte[] Payload { get; }
        public byte ChannelId { get; }
        public byte StatusCode { get; }

        public RelayServerMessage(RelayServerMessageType type, byte clientId = 0, byte[] payload = null,
            byte statusCode = 0, byte channelId = 0)
        {
            Type = type;
            ClientId = clientId;
            Payload = payload ?? Array.Empty<byte>();
            StatusCode = statusCode;
            ChannelId = channelId;
        }
    }

    /// <summary>
    /// V2 relay connection. Call Pump() regularly from Unity's main thread
    /// to dispatch queued events safely to Unity-facing code.
    /// </summary>
    public sealed class MultiGameRelayClient : IDisposable
    {
        private const byte HostHandshake = 0x11;
        private const byte ClientHandshake = 0x12;
        private const byte HostToClient = 0x03;
        private const byte ClientToHost = 0x04;
        private const byte RelayOk = 0xA0;
        private const byte ClientJoined = 0xA1;
        private const byte ClientLeft = 0xA2;
        private const byte RelayData = 0xA3;
        private const byte RoomAlreadyExists = 0xE1;
        private const byte InvalidRoomOrHandshake = 0xE2;
        private const byte RoomFull = 0xE3;

        private readonly ConcurrentQueue<RelayServerMessage> _events = new ConcurrentQueue<RelayServerMessage>();
        private readonly ConcurrentQueue<RelayConnectionState> _stateEvents = new ConcurrentQueue<RelayConnectionState>();
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
        private ClientWebSocket _socket;
        private CancellationTokenSource _cancellation;
        private Task _receiveTask;
        private bool _isHost;
        private int _disposed;

        public RelayConnectionState State { get; private set; } = RelayConnectionState.Disconnected;
        public string GameId { get; private set; }
        public string RoomCode { get; private set; }
        public bool IsHost => _isHost;

        public event Action<RelayConnectionState> StateChanged;
        public event Action<RelayServerMessage> MessageReceived;

        /// <summary>
        /// Connect as host. maxPlayers includes the host and must be 2..255.
        /// </summary>
        public Task ConnectAsHostAsync(string relayUrl, string gameId, string roomCode, byte maxPlayers,
            CancellationToken cancellationToken = default)
        {
            if (maxPlayers < 2) throw new ArgumentOutOfRangeException(nameof(maxPlayers), "maxPlayers must be 2..255.");
            return ConnectAsync(relayUrl, gameId, roomCode, true, maxPlayers, cancellationToken);
        }

        /// <summary>Connect as a client to an existing host room.</summary>
        public Task ConnectAsClientAsync(string relayUrl, string gameId, string roomCode,
            CancellationToken cancellationToken = default)
        {
            return ConnectAsync(relayUrl, gameId, roomCode, false, 0, cancellationToken);
        }

        private async Task ConnectAsync(string relayUrl, string gameId, string roomCode, bool isHost,
            byte maxPlayers, CancellationToken externalToken)
        {
            ThrowIfDisposed();
            if (State != RelayConnectionState.Disconnected && State != RelayConnectionState.Faulted)
                throw new InvalidOperationException("Relay client is already connecting or connected.");

            ValidateInputs(relayUrl, gameId, roomCode);
            GameId = gameId;
            RoomCode = roomCode;
            _isHost = isHost;
            SetState(RelayConnectionState.Connecting);

            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
            _socket = new ClientWebSocket();

            try
            {
                await _socket.ConnectAsync(new Uri(relayUrl), _cancellation.Token).ConfigureAwait(false);
                byte[] handshake = BuildHandshake(gameId, roomCode, isHost, maxPlayers);
                await _socket.SendAsync(new ArraySegment<byte>(handshake), WebSocketMessageType.Binary, true,
                    _cancellation.Token).ConfigureAwait(false);

                // The relay sends a one-byte acceptance/rejection before normal traffic.
                byte[] response = await ReceiveMessageAsync(_socket, _cancellation.Token).ConfigureAwait(false);
                if (response.Length != 1 || response[0] != RelayOk)
                {
                    byte status = response.Length > 0 ? response[0] : InvalidRoomOrHandshake;
                    _events.Enqueue(new RelayServerMessage(RelayServerMessageType.Rejected, statusCode: status));
                    SetState(RelayConnectionState.Faulted);
                    await CloseSocketAsync().ConfigureAwait(false);
                    return;
                }

                SetState(RelayConnectionState.Connected);
                _events.Enqueue(new RelayServerMessage(RelayServerMessageType.Connected));
                _receiveTask = ReceiveLoopAsync(_cancellation.Token);
            }
            catch
            {
                SetState(RelayConnectionState.Faulted);
                await CloseSocketAsync().ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>Host sends a FishNet/opaque transport packet to one connected client.</summary>
        public Task SendToClientAsync(byte clientId, byte channelId, byte[] payload, CancellationToken cancellationToken = default)
        {
            if (!_isHost) throw new InvalidOperationException("Only the host can send to a specific client.");
            return SendPacketAsync(HostToClient, clientId, channelId, payload, cancellationToken);
        }

        /// <summary>Client sends a FishNet packet to the host.</summary>
        public Task SendToHostAsync(byte channelId, byte[] payload, CancellationToken cancellationToken = default)
        {
            if (_isHost) throw new InvalidOperationException("The host does not send through SendToHostAsync.");
            return SendPacketAsync(ClientToHost, null, channelId, payload, cancellationToken);
        }

        private async Task SendPacketAsync(byte routingByte, byte? clientId, byte channelId, byte[] payload, CancellationToken token)
        {
            EnsureConnected();
            if (payload == null) throw new ArgumentNullException(nameof(payload));
            if (payload.Length > 16 * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(payload));

            int headerLength = clientId.HasValue ? 7 : 6;
            byte[] packet = new byte[payload.Length + headerLength];
            packet[0] = routingByte;
            int offset = 1;
            if (clientId.HasValue) packet[offset++] = clientId.Value;
            packet[offset++] = channelId;
            WriteInt32LittleEndian(packet, offset, payload.Length);
            offset += 4;
            Buffer.BlockCopy(payload, 0, packet, offset, payload.Length);

            await _sendLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                EnsureConnected();
                await _socket.SendAsync(new ArraySegment<byte>(packet), WebSocketMessageType.Binary, true, token)
                    .ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        /// <summary>Dispatch queued relay events. Call from Update() on Unity's main thread.</summary>
        public void Pump(int maxMessages = 256)
        {
            int count = 0;
            while (count++ < maxMessages && _stateEvents.TryDequeue(out RelayConnectionState state))
                StateChanged?.Invoke(state);

            count = 0;
            while (count++ < maxMessages && _events.TryDequeue(out RelayServerMessage message))
                MessageReceived?.Invoke(message);
        }

        public async Task DisconnectAsync()
        {
            if (State == RelayConnectionState.Disconnected) return;
            SetState(RelayConnectionState.Closing);
            if (_cancellation != null) _cancellation.Cancel();
            await CloseSocketAsync().ConfigureAwait(false);
            SetState(RelayConnectionState.Disconnected);
        }

        private async Task ReceiveLoopAsync(CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested && _socket != null && _socket.State == WebSocketState.Open)
                {
                    byte[] packet = await ReceiveMessageAsync(_socket, token).ConfigureAwait(false);
                    if (packet.Length == 0) continue;

                    switch (packet[0])
                    {
                        case ClientJoined:
                            if (_isHost && packet.Length >= 2)
                                _events.Enqueue(new RelayServerMessage(RelayServerMessageType.ClientJoined, packet[1]));
                            break;
                        case ClientLeft:
                            if (packet.Length >= 2)
                            {
                                if (!_isHost && packet[1] == 0xFF)
                                    _events.Enqueue(new RelayServerMessage(RelayServerMessageType.HostDisconnected));
                                else
                                    _events.Enqueue(new RelayServerMessage(RelayServerMessageType.ClientLeft, packet[1]));
                            }
                            break;
                        case RelayData:
                            if (_isHost)
                            {
                                if (packet.Length >= 2)
                                {
                                    if (!TryReadDataFrame(packet, 2, out byte channel, out byte[] hostPayload))
                                        break;
                                    _events.Enqueue(new RelayServerMessage(RelayServerMessageType.Data,
                                        packet[1], hostPayload, channelId: channel));
                                }
                            }
                            else
                            {
                                if (!TryReadDataFrame(packet, 1, out byte channel, out byte[] clientPayload))
                                    break;
                                _events.Enqueue(new RelayServerMessage(RelayServerMessageType.Data,
                                    0, clientPayload, channelId: channel));
                            }
                            break;
                        case RoomAlreadyExists:
                        case InvalidRoomOrHandshake:
                        case RoomFull:
                            _events.Enqueue(new RelayServerMessage(RelayServerMessageType.Rejected, statusCode: packet[0]));
                            break;
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (WebSocketException)
            {
                if (!token.IsCancellationRequested)
                    _events.Enqueue(new RelayServerMessage(RelayServerMessageType.Error));
            }
            finally
            {
                if (State == RelayConnectionState.Connected)
                    SetState(RelayConnectionState.Disconnected);
            }
        }

        private static async Task<byte[]> ReceiveMessageAsync(ClientWebSocket socket, CancellationToken token)
        {
            var buffer = new byte[8192];
            using (var stream = new System.IO.MemoryStream())
            {
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                        throw new WebSocketException("Relay closed the WebSocket.");
                    stream.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);
                return stream.ToArray();
            }
        }

        private static byte[] BuildHandshake(string gameId, string roomCode, bool isHost, byte maxPlayers)
        {
            byte[] id = Encoding.ASCII.GetBytes(gameId);
            byte[] code = Encoding.ASCII.GetBytes(roomCode);
            byte[] packet = new byte[2 + id.Length + 6 + (isHost ? 1 : 0)];
            packet[0] = isHost ? HostHandshake : ClientHandshake;
            packet[1] = (byte)id.Length;
            Buffer.BlockCopy(id, 0, packet, 2, id.Length);
            Buffer.BlockCopy(code, 0, packet, 2 + id.Length, 6);
            if (isHost) packet[packet.Length - 1] = maxPlayers;
            return packet;
        }

        private static void ValidateInputs(string relayUrl, string gameId, string roomCode)
        {
            if (string.IsNullOrWhiteSpace(relayUrl)) throw new ArgumentException("Relay URL is required.", nameof(relayUrl));
            Uri uri;
            if (!Uri.TryCreate(relayUrl, UriKind.Absolute, out uri) ||
                (uri.Scheme != "ws" && uri.Scheme != "wss"))
                throw new ArgumentException("Relay URL must use ws:// or wss://.", nameof(relayUrl));
            if (string.IsNullOrWhiteSpace(gameId) || gameId.Length > 48)
                throw new ArgumentException("gameId must contain 1..48 lowercase ASCII characters.", nameof(gameId));
            foreach (char c in gameId)
                if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '-'))
                    throw new ArgumentException("gameId may only contain a-z, 0-9, _ and -.", nameof(gameId));
            if (string.IsNullOrWhiteSpace(roomCode) || roomCode.Length != 6)
                throw new ArgumentException("Room code must contain exactly 6 characters.", nameof(roomCode));
            foreach (char c in roomCode)
                if ("ABCDEFGHJKLMNPQRSTUVWXYZ23456789".IndexOf(c) < 0)
                    throw new ArgumentException("Room code contains an unsupported character.", nameof(roomCode));
        }

        private static bool TryReadDataFrame(byte[] packet, int offset, out byte channelId, out byte[] payload)
        {
            channelId = 0;
            payload = Array.Empty<byte>();
            if (packet == null || packet.Length < offset + 5)
                return false;

            channelId = packet[offset];
            int length = ReadInt32LittleEndian(packet, offset + 1);
            if (length < 0 || length > 16 * 1024 * 1024 || packet.Length != offset + 5 + length)
                return false;

            payload = new byte[length];
            if (length > 0)
                Buffer.BlockCopy(packet, offset + 5, payload, 0, length);
            return true;
        }

        private static int ReadInt32LittleEndian(byte[] data, int offset)
        {
            return data[offset] | (data[offset + 1] << 8) |
                (data[offset + 2] << 16) | (data[offset + 3] << 24);
        }

        private static void WriteInt32LittleEndian(byte[] data, int offset, int value)
        {
            data[offset] = (byte)value;
            data[offset + 1] = (byte)(value >> 8);
            data[offset + 2] = (byte)(value >> 16);
            data[offset + 3] = (byte)(value >> 24);
        }

        private void SetState(RelayConnectionState state)
        {
            State = state;
            _stateEvents.Enqueue(state);
        }

        private void EnsureConnected()
        {
            ThrowIfDisposed();
            if (State != RelayConnectionState.Connected || _socket == null || _socket.State != WebSocketState.Open)
                throw new InvalidOperationException("Relay is not connected.");
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(MultiGameRelayClient));
        }

        private async Task CloseSocketAsync()
        {
            if (_socket != null)
            {
                try
                {
                    if (_socket.State == WebSocketState.Open || _socket.State == WebSocketState.CloseReceived)
                        await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Client disconnect",
                            CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
                _socket.Dispose();
                _socket = null;
            }
            _cancellation?.Dispose();
            _cancellation = null;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { _cancellation?.Cancel(); } catch { }
            try { _socket?.Abort(); _socket?.Dispose(); } catch { }
            _socket = null;
            _cancellation?.Dispose();
            _cancellation = null;
            _sendLock.Dispose();
            SetState(RelayConnectionState.Disconnected);
        }
    }
}
