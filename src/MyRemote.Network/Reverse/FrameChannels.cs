using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Security;
using System.Net.Sockets;
using MyRemote.Network.Protocol;
using SIPSorcery.Net;

namespace MyRemote.Network.Reverse;

/// <summary>
/// An encrypted, ordered frame pipe between two peers (WebRTC DataChannel or TLS over TCP).
/// Until the session is established <see cref="MaxFrameBytes"/> stays at the small handshake limit.
/// </summary>
internal abstract class FrameChannel : IDisposable
{
    private int _closed;
    private readonly Func<string?> _binding;

    protected FrameChannel(Func<string?> binding) => _binding = binding;

    /// <summary>Channel binding signed in the handshake (TLS cert hash or DTLS fingerprints); empty = unusable.</summary>
    public string Binding => _binding() ?? string.Empty;
    public abstract string Kind { get; }
    public abstract bool IsOpen { get; }
    public abstract bool IsCongested { get; }
    public abstract ulong BufferedBytes { get; }
    /// <summary>Picture bytes that may be queued without delaying mouse and keyboard noticeably.</summary>
    public abstract int FrameBudgetBytes { get; }
    public int MaxFrameBytes { get; set; } = SessionHandshake.MaxHandshakeFrameBytes;

    public event Action<FrameChannel, WireMessageType, byte[]>? FrameReceived;
    public event Action<FrameChannel>? Closed;

    public abstract Task SendAsync(WireMessageType type, ReadOnlyMemory<byte> payload, CancellationToken ct);

    protected void OnFrame(WireMessageType type, byte[] payload) => FrameReceived?.Invoke(this, type, payload);

    protected void OnClosed()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0) Closed?.Invoke(this);
    }

    public bool IsClosed => Volatile.Read(ref _closed) == 1;

    public abstract void Dispose();
}

/// <summary>WebRTC DataChannel with app-level chunking (13-byte header, ≤16 000-byte chunks).</summary>
internal sealed class DataChannelFrameChannel : FrameChannel
{
    private const int MaxChunkBytes = 16000;
    private readonly RTCDataChannel _dc;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<uint, ChunkAssembly> _assemblies = new();
    private uint _nextMsgId;

    public DataChannelFrameChannel(RTCDataChannel dc, Func<string?> binding) : base(binding)
    {
        _dc = dc;
        _dc.onmessage += (_, _, data) => Receive(data);
        _dc.onclose += OnClosed;
    }

    public override string Kind => "Direct P2P (WebRTC)";

    /// <summary>The peer connection this channel belongs to (an attempt may run two legs).</summary>
    public object? Owner { get; init; }
    public override bool IsOpen => !IsClosed && _dc.readyState == RTCDataChannelState.open;
    public override ulong BufferedBytes => _dc.bufferedAmount;
    public override bool IsCongested => MeasureQueue() > _speed.QueueLimit;
    public override int FrameBudgetBytes => _speed.QueueLimit;

    private readonly LinkSpeed _speed = new();
    private long _enqueued;
    private int _tuned;

    private long MeasureQueue()
    {
        long queued = (long)_dc.bufferedAmount;
        _speed.Update(Volatile.Read(ref _enqueued) - queued, queued, Environment.TickCount64);
        return queued;
    }

    private void Receive(byte[] packet)
    {
        if (packet.Length < 13) return;
        uint msgId = BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(0, 4));
        ushort chunkIdx = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(4, 2));
        ushort totalChunks = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(6, 2));
        var type = (WireMessageType)packet[8];
        int totalLen = BinaryPrimitives.ReadInt32BigEndian(packet.AsSpan(9, 4));

        int limit = MaxFrameBytes;
        if (!Enum.IsDefined(type) || totalLen < 0 || totalLen > limit || totalChunks == 0 ||
            totalChunks > (limit / MaxChunkBytes) + 1)
        {
            return;
        }

        byte[] body = packet[13..];
        if (totalChunks == 1)
        {
            if (body.Length == totalLen) OnFrame(type, body);
            return;
        }

        // Bound memory: few concurrent partial messages before authentication, more afterwards.
        int maxAssemblies = limit <= SessionHandshake.MaxHandshakeFrameBytes ? 2 : 32;
        if (!_assemblies.ContainsKey(msgId) && _assemblies.Count >= maxAssemblies) return;

        var assembly = _assemblies.GetOrAdd(msgId, _ => new ChunkAssembly(totalChunks, totalLen));
        if (assembly.TotalChunks != totalChunks || assembly.TotalLength != totalLen)
        {
            _assemblies.TryRemove(msgId, out _);
            return;
        }

        if (assembly.Add(chunkIdx, body))
        {
            _assemblies.TryRemove(msgId, out _);
            var complete = assembly.Assemble();
            if (complete is not null) OnFrame(type, complete);
        }
    }

    public override async Task SendAsync(WireMessageType type, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        if (!IsOpen) return;

        if (Interlocked.Exchange(ref _tuned, 1) == 0) SctpTuning.Apply(Owner);

        // Bulk file data must never queue up: mouse, keyboard and picture would have to wait behind it.
        if (type == WireMessageType.FileChunk)
        {
            while (IsOpen && MeasureQueue() > _speed.QueueLimit)
            {
                await Task.Delay(10, ct).ConfigureAwait(false);
            }
        }

        uint msgId = Interlocked.Increment(ref _nextMsgId);
        int totalLen = payload.Length;
        ushort totalChunks = (ushort)Math.Max(1, (totalLen + MaxChunkBytes - 1) / MaxChunkBytes);

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (ushort i = 0; i < totalChunks && IsOpen; i++)
            {
                int offset = i * MaxChunkBytes;
                int count = Math.Min(MaxChunkBytes, totalLen - offset);
                byte[] packet = new byte[13 + count];
                BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(0, 4), msgId);
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4, 2), i);
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6, 2), totalChunks);
                packet[8] = (byte)type;
                BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(9, 4), totalLen);
                if (count > 0) payload.Slice(offset, count).CopyTo(packet.AsMemory(13));
                Interlocked.Add(ref _enqueued, packet.Length);
                _dc.send(packet);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public override void Dispose()
    {
        try { _dc.close(); } catch { /* ignore */ }
        _assemblies.Clear();
        OnClosed();
    }

    private sealed class ChunkAssembly(ushort totalChunks, int totalLength)
    {
        private readonly byte[]?[] _chunks = new byte[totalChunks][];
        private int _received;
        private int _bytes;

        public ushort TotalChunks { get; } = totalChunks;
        public int TotalLength { get; } = totalLength;

        public bool Add(ushort index, byte[] data)
        {
            if (index >= _chunks.Length || _chunks[index] is not null) return false;
            if (Interlocked.Add(ref _bytes, data.Length) > TotalLength) return false;
            _chunks[index] = data;
            return Interlocked.Increment(ref _received) == _chunks.Length;
        }

        public byte[]? Assemble()
        {
            var result = new byte[TotalLength];
            int offset = 0;
            foreach (var c in _chunks)
            {
                if (c is null || offset + c.Length > TotalLength) return null;
                Buffer.BlockCopy(c, 0, result, offset, c.Length);
                offset += c.Length;
            }
            return offset == TotalLength ? result : null;
        }
    }
}

/// <summary>TLS 1.2/1.3 over TCP (used for reverse dial-back connections).</summary>
internal sealed class TlsFrameChannel : FrameChannel
{
    private readonly TcpClient _tcp;
    private readonly SslStream _ssl;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private int _pendingWrites;
    private int _reading;

    public TlsFrameChannel(TcpClient tcp, SslStream ssl, string binding, string kind) : base(() => binding)
    {
        _tcp = tcp;
        try { _tcp.NoDelay = true; } catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { /* already closed */ }
        _ssl = ssl;
        Kind = kind;
    }

    public override string Kind { get; }
    public override bool IsOpen => !IsClosed && _tcp.Connected;
    public override ulong BufferedBytes => 0;
    public override bool IsCongested => Volatile.Read(ref _pendingWrites) > 1;
    public override int FrameBudgetBytes => 256 * 1024;

    public void StartReading()
    {
        if (Interlocked.Exchange(ref _reading, 1) == 0) _ = Task.Run(ReadLoopAsync);
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var frame = await WireFraming.ReadFrameAsync(_ssl, _cts.Token, MaxFrameBytes).ConfigureAwait(false);
                if (frame is null) break;
                OnFrame(frame.Type, frame.Payload);
            }
        }
        catch
        {
            // closed or malformed: the channel ends
        }
        finally
        {
            OnClosed();
        }
    }

    public override async Task SendAsync(WireMessageType type, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        if (!IsOpen) return;
        Interlocked.Increment(ref _pendingWrites);
        try
        {
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await WireFraming.WriteFrameAsync(_ssl, type, payload, ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
        {
            Dispose();
        }
        finally
        {
            Interlocked.Decrement(ref _pendingWrites);
        }
    }

    public override void Dispose()
    {
        _cts.Cancel();
        try { _ssl.Dispose(); } catch { /* ignore */ }
        try { _tcp.Dispose(); } catch { /* ignore */ }
        OnClosed();
    }
}
