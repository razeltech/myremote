using System.Diagnostics;
using System.IO;
using Microsoft.Extensions.Logging;

namespace MyRemote.Desktop.Services;

/// <summary>
/// Detects whether Windows Firewall lets other PCs on the local network reach MyRemote, and adds the rule on request.
/// Without the rule, this PC can still connect OUT (and be reached through the internet path, where it dials out),
/// but PCs on the same Wi-Fi cannot connect IN directly.
/// </summary>
public sealed class FirewallService(ILogger<FirewallService> logger)
{
    private const int DirectionIn = 1;
    private const int ActionAllow = 1;
    private const int ActionBlock = 0;
    private const int ProfileDomain = 1, ProfilePrivate = 2;

    public static string? ExePath => Environment.ProcessPath;

    /// <summary>True when inbound connections to this exe are allowed on private (home/work) networks.</summary>
    public bool IsInboundAllowed()
    {
        var exe = ExePath;
        if (string.IsNullOrEmpty(exe)) return true;

        try
        {
            var type = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
            if (type is null) return true;
            dynamic policy = Activator.CreateInstance(type)!;

            // Firewall switched off for the private profile → nothing blocks us.
            if (!(bool)policy.FirewallEnabled[ProfilePrivate]) return true;

            bool allowed = false, blocked = false;
            foreach (dynamic rule in policy.Rules)
            {
                string? app = rule.ApplicationName;
                if (app is null || !string.Equals(Path.GetFullPath(app), exe, StringComparison.OrdinalIgnoreCase)) continue;
                if ((int)rule.Direction != DirectionIn || !(bool)rule.Enabled) continue;
                if (((int)rule.Profiles & ProfilePrivate) == 0) continue;
                if ((int)rule.Action == ActionBlock) blocked = true;
                else if ((int)rule.Action == ActionAllow) allowed = true;
            }

            return allowed && !blocked; // block rules win in Windows Firewall
        }
        catch (Exception ex)
        {
            logger.LogDebug("Firewall check failed: {Message}", ex.Message);
            return true; // unknown: don't nag
        }
    }

    /// <summary>
    /// Replaces any inbound rules for this exe with one "allow on private/domain networks" rule (public Wi-Fi stays
    /// closed; the internet path works there anyway). Shows the Windows admin prompt. Returns true if it ran.
    /// </summary>
    public async Task<bool> AllowInboundAsync()
    {
        var exe = ExePath;
        if (string.IsNullOrEmpty(exe) || exe.Contains('"')) return false;

        var script =
            $"/c netsh advfirewall firewall delete rule name=all dir=in program=\"{exe}\" & " +
            $"netsh advfirewall firewall add rule name=\"MyRemote\" dir=in action=allow program=\"{exe}\" enable=yes profile=private,domain";
        try
        {
            using var proc = Process.Start(new ProcessStartInfo("cmd.exe", script)
            {
                UseShellExecute = true,
                Verb = "runas",          // Windows asks the user for admin approval
                WindowStyle = ProcessWindowStyle.Hidden
            });
            if (proc is null) return false;
            await proc.WaitForExitAsync().ConfigureAwait(false);
            logger.LogInformation("Firewall rule for {Exe} updated (exit {Code})", exe, proc.ExitCode);
            return true;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            logger.LogInformation("Firewall change cancelled by the user");
            return false;
        }
    }
}
