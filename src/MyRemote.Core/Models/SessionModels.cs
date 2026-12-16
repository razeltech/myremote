namespace MyRemote.Core.Models;

public enum ConnectionState
{
    Idle = 0,
    Discovering = 1,
    Connecting = 2,
    AwaitingHostApproval = 3,
    Connected = 4,
    Reconnecting = 5,
    Disconnecting = 6,
    Failed = 7
}

public enum ThemeMode
{
    Dark = 0,
    Light = 1
}

public enum TransportMode
{
    LanDirect = 0,
    InternetDirect = 1,
    InternetRelay = 2,
    /// <summary>Internet session where the host PC dialed out to the controller's own (UPnP-mapped) port.</summary>
    InternetReverse = 3
}

[Flags]
public enum SessionPermissions
{
    None = 0,
    ViewScreen = 1 << 0,
    MouseInput = 1 << 1,
    KeyboardInput = 1 << 2,
    ClipboardShare = 1 << 3,
    FileTransfer = 1 << 4,
    SessionChat = 1 << 5,
    VoiceChat = 1 << 6,
    AllControl = ViewScreen | MouseInput | KeyboardInput | ClipboardShare | FileTransfer | SessionChat | VoiceChat
}

public sealed record SessionRequest(
    string RequestId,
    string RequesterDeviceId,
    string RequesterDisplayName,
    string RequesterIpAddress,
    SessionPermissions RequestedPermissions,
    DateTimeOffset RequestedAtUtc,
    string Nonce,
    string SecurityCode = "",
    bool IsKnownDevice = false,
    bool IsResume = false);

public sealed record SessionApprovalResult(
    bool Approved,
    SessionPermissions GrantedPermissions,
    string? SessionToken,
    string? Reason);

public sealed record RemoteSession(
    string SessionId,
    string LocalDeviceId,
    string RemoteDeviceId,
    string RemoteDisplayName,
    string RemoteEndpoint,
    bool IsHost,
    TransportMode Transport,
    SessionPermissions GrantedPermissions,
    DateTimeOffset StartedAtUtc,
    string SessionToken,
    string RemoteSecurityCode = "",
    bool RemoteIsKnownDevice = false);

public sealed record DiscoveredPeer(
    string DeviceId,
    string DisplayName,
    string IpAddress,
    int Port,
    string OperatingSystem,
    DateTimeOffset LastSeenUtc);

public sealed record SessionHistoryEntry(
    long Id,
    string RemoteDeviceId,
    string RemoteDisplayName,
    bool WasHost,
    TransportMode Transport,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? EndedAtUtc,
    string Outcome);

/// <summary>A remote device whose public key we have verified and pinned (trust on first use).</summary>
public sealed record KnownPeer(
    string DeviceId,
    string PublicKeySpkiBase64,
    string SecurityCode,
    string DisplayName,
    DateTimeOffset FirstSeenUtc,
    DateTimeOffset LastSeenUtc);

public sealed class AppSettings
{
    public string DisplayName { get; set; } = Environment.MachineName;
    public ThemeMode Theme { get; set; } = ThemeMode.Dark;
    public int ListenPort { get; set; } = 48720;
    public int DiscoveryPort { get; set; } = 48721;
    public bool EnableLanDiscovery { get; set; } = true;
    public int TargetFps { get; set; } = 30;
    public int JpegQuality { get; set; } = 75;
    public bool AllowInputByDefaultInPrompt { get; set; } = true;
    public bool AllowClipboardByDefaultInPrompt { get; set; } = false;
    public bool AllowFileTransferByDefaultInPrompt { get; set; } = false;
    public string StunServer { get; set; } = "stun.l.google.com:19302";
    public string CustomSignalingUrl { get; set; } = string.Empty;
    /// <summary>One or more TURN URLs, comma separated, e.g. "turn:relay.example.com:3478,turns:relay.example.com:5349".</summary>
    public string CustomTurnServer { get; set; } = string.Empty;
    public string TurnUsername { get; set; } = string.Empty;
    public string TurnPassword { get; set; } = string.Empty;

    /// <summary>Let the client PC dial back to this PC through a temporary router port (UPnP) when direct P2P fails.</summary>
    public bool EnableReverseConnections { get; set; } = true;

    /// <summary>
    /// Stable secret used when registering the Device ID with the signaling server. With the SAME token a reconnect
    /// (network switch, app restart) takes over the old registration at once; a new token gets "ID taken" until the
    /// server times the old one out. Generated on first start.
    /// </summary>
    public string SignalingToken { get; set; } = string.Empty;

    /// <summary>Block the technician's mouse/keyboard on command prompts, PowerShell, Task Manager, Registry Editor and Windows Security (default for the consent dialog).</summary>
    public bool ProtectSystemToolsByDefault { get; set; } = true;

    /// <summary>Only devices already in Known devices may send connection requests (others are declined silently).</summary>
    public bool OnlyKnownDevicesMayRequest { get; set; }

    /// <summary>Send this PC's wallpaper picture to the technician (shown on their recent cards).</summary>
    public bool ShareWallpaper { get; set; } = true;

    /// <summary>Technician side: open sessions in full screen.</summary>
    public bool StartSessionsFullScreen { get; set; }

    /// <summary>Technician side: picture quality at session start (0 best, 1 balanced, 2 fastest).</summary>
    public int DefaultViewQuality { get; set; } = 1;
}
