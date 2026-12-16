using System.Reflection;
using SIPSorcery.Net;

namespace MyRemote.Network.Reverse;

/// <summary>
/// Estimates how fast a link really delivers and derives how much may wait in its queue. Everything in a session shares
/// one ordered channel, so queued picture or file data delays the next mouse click by exactly its transmission time.
/// </summary>
internal sealed class LinkSpeed
{
    internal const int MinQueue = 16 * 1024;
    internal const int MaxQueue = 384 * 1024;
    private const double QueueSeconds = 0.08;
    private const double StartBytesPerSecond = 300 * 1024;

    private readonly Lock _lock = new();
    private double _bytesPerSecond = StartBytesPerSecond;
    private long _markTime = -1, _markSent;
    private int _queueLimit = (int)(StartBytesPerSecond * QueueSeconds);

    public int QueueLimit => Volatile.Read(ref _queueLimit);

    /// <param name="sent">Bytes that left the queue so far.</param>
    /// <param name="queued">Bytes still waiting.</param>
    public void Update(long sent, long queued, long nowMs)
    {
        lock (_lock)
        {
            if (_markTime < 0)
            {
                if (queued > 0) Mark(sent, nowMs);
                return;
            }

            long elapsed = nowMs - _markTime;
            if (queued <= 0)
            {
                // Ran empty: the link did at least this much, so this can only raise the estimate.
                if (elapsed < 15) return;
                double atLeast = (sent - _markSent) * 1000.0 / elapsed;
                if (atLeast > _bytesPerSecond) Set(_bytesPerSecond * 0.5 + Math.Min(atLeast, _bytesPerSecond * 4) * 0.5);
                _markTime = -1;
                return;
            }

            if (elapsed < 200) return;
            Set(_bytesPerSecond * 0.6 + Math.Max(0, sent - _markSent) * 1000.0 / elapsed * 0.4);
            Mark(sent, nowMs);
        }
    }

    private void Mark(long sent, long nowMs)
    {
        _markSent = sent;
        _markTime = nowMs;
    }

    private void Set(double bytesPerSecond)
    {
        _bytesPerSecond = bytesPerSecond;
        Volatile.Write(ref _queueLimit, (int)Math.Clamp(bytesPerSecond * QueueSeconds, MinQueue, MaxQueue));
    }
}

/// <summary>
/// The WebRTC library sends at most a few packets per 50 ms, which limits the speed on ordinary Internet links.
/// A period of 10 ms roughly doubled the throughput in repeated measurements (50 ms round trip, with and without loss).
/// The library has no public setting for it; if a future version renames the field, its default simply stays.
/// </summary>
internal static class SctpTuning
{
    internal const int BurstPeriodMs = 10;

    public static bool Apply(object? peerConnection)
    {
        try
        {
            if (peerConnection is not RTCPeerConnection pc || pc.sctp?.RTCSctpAssociation is not { } association) return false;
            var sender = Field(association, "_dataSender")?.GetValue(association);
            if (sender is null || Field(sender, "_burstPeriodMilliseconds") is not { } period || period.FieldType != typeof(int)) return false;
            period.SetValue(sender, BurstPeriodMs);
            return true;
        }
        catch (Exception ex) when (ex is FieldAccessException or TargetException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static FieldInfo? Field(object target, string name)
    {
        for (var type = target.GetType(); type is not null; type = type.BaseType)
        {
            if (type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public) is { } field) return field;
        }
        return null;
    }
}
