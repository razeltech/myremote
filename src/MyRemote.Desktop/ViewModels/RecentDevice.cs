namespace MyRemote.Desktop.ViewModels;

/// <summary>One card per remote PC in "Recent connections" (latest session wins).</summary>
public sealed record RecentDevice(string DeviceId, string DisplayName, bool LastWasIncoming, DateTimeOffset LastAtUtc, int SessionCount, bool IsOnLan = false, bool? IsOnline = null)
{
    /// <summary>Green dot: seen on this network or answered over the internet.</summary>
    public bool IsAvailable => IsOnLan || IsOnline == true;

    /// <summary>Grey "Offline" badge: the internet service says MyRemote is not running there.</summary>
    public bool IsOffline => !IsOnLan && IsOnline == false;

    public string StatusTip => IsOnLan ? "On this network now" : IsOnline == true ? "Online" : IsOffline ? "Offline: MyRemote is not running there" : "Checking…";

    public string Title => string.IsNullOrWhiteSpace(DisplayName) || DisplayName == DeviceId ? DeviceId : DisplayName;

    public string Subtitle =>
        $"{(LastWasIncoming ? "Connected to you" : "You connected")} · {Ago(LastAtUtc)}" +
        (SessionCount > 1 ? $" · {SessionCount} sessions" : "");

    private static string Ago(DateTimeOffset t)
    {
        var d = DateTimeOffset.UtcNow - t;
        if (d < TimeSpan.FromMinutes(1)) return "just now";
        if (d < TimeSpan.FromHours(1)) return $"{(int)d.TotalMinutes} min ago";
        if (d < TimeSpan.FromDays(1)) return $"{(int)d.TotalHours} h ago";
        if (d < TimeSpan.FromDays(7)) return $"{(int)d.TotalDays} d ago";
        return t.ToLocalTime().ToString("d MMM yyyy");
    }
}
