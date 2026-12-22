using Godot;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace RustBuild;

// AI assistant remote access. Off by default: the server stays on 127.0.0.1 unless "Allow other computers" is ticked. Remote requests still
// need the token; an optional address list limits who may connect; repeated wrong tokens from one address block it for a while.
// Plain HTTP: the token travels unencrypted, so the page says to use it on trusted networks (or through an SSH tunnel / VPN).
public partial class Main
{
    bool _mcpRemote;              // listen on all interfaces
    string _mcpAllowFrom = "";    // comma list of addresses or CIDR ranges; empty = any address (token still required)
    readonly ConcurrentDictionary<string, (int fails, DateTime first, DateTime blockedUntil)> _mcpFails = new();
    const int McpFailLimit = 10, McpFailWindowMin = 5, McpBlockMin = 10;

    void McpRemoteLoadPrefs(ConfigFile cf)
    {
        _mcpRemote = (bool)cf.GetValue("mcp", "remote", false);
        _mcpAllowFrom = (string)cf.GetValue("mcp", "allowFrom", "");
    }

    void McpRemoteSavePrefs(ConfigFile cf)
    {
        cf.SetValue("mcp", "remote", _mcpRemote);
        cf.SetValue("mcp", "allowFrom", _mcpAllowFrom ?? "");
    }

    // This computer's LAN addresses (IPv4, up interfaces, no loopback / link-local), for the status line and client setups.
    static string[] McpLanAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a) && !a.ToString().StartsWith("169.254."))
                .Select(a => a.ToString()).Distinct().ToArray();
        }
        catch { return Array.Empty<string>(); }
    }

    string McpHostForClients => _mcpRemote ? (McpLanAddresses().FirstOrDefault() ?? "127.0.0.1") : "127.0.0.1";

    static IPAddress McpRemoteIp(string remote)
    {
        if (string.IsNullOrEmpty(remote)) return null;
        try { return IPEndPoint.Parse(remote).Address is var a && a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : IPEndPoint.Parse(remote).Address; }
        catch { return IPAddress.TryParse(remote, out var ip) ? ip : null; }
    }

    // null = allowed; else the reason it is refused.
    string McpRemoteRefusal(string remote)
    {
        var ip = McpRemoteIp(remote);
        if (ip == null) return null;
        if (IPAddress.IsLoopback(ip)) return null;
        if (!_mcpRemote) return "other computers are not allowed (Preferences ▸ AI Assistant ▸ Allow other computers)";
        string key = ip.ToString();
        if (_mcpFails.TryGetValue(key, out var f) && f.blockedUntil > DateTime.UtcNow) return $"too many wrong tokens from {key}: blocked for a few minutes";
        var list = (_mcpAllowFrom ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (list.Length > 0 && !list.Any(e => McpAddrMatch(ip, e.Trim()))) return $"{key} is not in the allowed address list";
        return null;
    }

    static bool McpAddrMatch(IPAddress ip, string entry)
    {
        try
        {
            int slash = entry.IndexOf('/');
            if (slash < 0) return IPAddress.TryParse(entry, out var one) && (one.IsIPv4MappedToIPv6 ? one.MapToIPv4() : one).Equals(ip);
            var net = IPAddress.Parse(entry[..slash]); int bits = int.Parse(entry[(slash + 1)..]);
            byte[] a = ip.GetAddressBytes(), b = net.GetAddressBytes();
            if (a.Length != b.Length || bits < 0 || bits > a.Length * 8) return false;
            for (int i = 0; i < bits; i++)
                if (((a[i >> 3] >> (7 - (i & 7))) & 1) != ((b[i >> 3] >> (7 - (i & 7))) & 1)) return false;
            return true;
        }
        catch { return false; }
    }

    void McpRemoteNoteFail(string remote)
    {
        var ip = McpRemoteIp(remote);
        if (ip == null || IPAddress.IsLoopback(ip)) return;
        var now = DateTime.UtcNow;
        _mcpFails.AddOrUpdate(ip.ToString(), _ => (1, now, DateTime.MinValue), (_, f) =>
        {
            if ((now - f.first).TotalMinutes > McpFailWindowMin) f = (0, now, DateTime.MinValue);
            int n = f.fails + 1;
            return (n, f.first, n >= McpFailLimit ? now.AddMinutes(McpBlockMin) : f.blockedUntil);
        });
    }

}
