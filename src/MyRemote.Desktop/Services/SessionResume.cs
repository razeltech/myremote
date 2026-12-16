using MyRemote.Core.Models;

namespace MyRemote.Desktop.Services;

internal enum ResumeAnswer
{
    /// <summary>Ask the user, like every new connection.</summary>
    Ask,
    /// <summary>Continue the session the user accepted before the connection was lost.</summary>
    Continue,
    /// <summary>Say no without asking: an automatic attempt that nothing is waiting for.</summary>
    RefuseResume,
    /// <summary>Say no without asking: this PC is waiting for someone else.</summary>
    RefuseBusy
}

/// <summary>
/// The only case in which a connection is accepted without a new click, kept deliberately narrow: the connection was
/// LOST (nobody ended the session), the same device proves its identity again, it happens within two minutes, and it
/// gets at most the permissions it had at that moment. While this is open the session panel shows it, and the user can
/// stop it there or with Ctrl+Alt+F12.
/// </summary>
internal sealed class SessionResume
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan StartAllowance = TimeSpan.FromSeconds(20);

    private readonly Lock _lock = new();
    private string? _deviceId;
    private SessionPermissions _permissions;
    private DateTime _until;
    private bool _continuing;

    public void Open(RemoteSession lost, DateTime now)
    {
        lock (_lock)
        {
            _deviceId = lost.RemoteDeviceId;
            _permissions = lost.GrantedPermissions;
            _until = now + Window;
            _continuing = false;
        }
    }

    public bool IsOpen { get { lock (_lock) return _deviceId is not null; } }

    /// <summary>Stops waiting. True when something was being waited for.</summary>
    public bool Close()
    {
        lock (_lock)
        {
            bool open = _deviceId is not null;
            _deviceId = null;
            return open;
        }
    }

    /// <summary>Closes when the time is over; false while it is still open.</summary>
    public bool CloseIfOver(DateTime now)
    {
        lock (_lock) return _deviceId is null || (now >= _until && Close());
    }

    /// <summary>The request's device ID is already proven by its signature at this point.</summary>
    public (ResumeAnswer Answer, SessionPermissions Permissions) Decide(SessionRequest request, DateTime now)
    {
        lock (_lock)
        {
            bool waiting = _deviceId is not null && now < _until;
            bool same = waiting && string.Equals(_deviceId, request.RequesterDeviceId, StringComparison.Ordinal);
            if (request.IsResume)
            {
                if (!same) return (ResumeAnswer.RefuseResume, SessionPermissions.None);
                _continuing = true;
                if (_until < now + StartAllowance) _until = now + StartAllowance;
                return (ResumeAnswer.Continue, _permissions & request.RequestedPermissions);
            }
            if (waiting && !same) return (ResumeAnswer.RefuseBusy, SessionPermissions.None);
            _deviceId = null; // a new, manual request replaces the waiting
            _continuing = false;
            return (ResumeAnswer.Ask, SessionPermissions.None);
        }
    }

    /// <summary>
    /// A session starts. False when it was let in as a continuation but the user has stopped that in the meantime.
    /// </summary>
    public bool OnSessionStarted(string deviceId)
    {
        lock (_lock)
        {
            bool allowed = !_continuing || _deviceId == deviceId;
            _continuing = false;
            _deviceId = null;
            return allowed;
        }
    }
}
