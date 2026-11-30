using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace ThemisOJ.Services;

public sealed class RadminNetworkHelper
{
    private readonly bool _enforceRadminOnly;
    private readonly List<(IPAddress Network, int PrefixLength)> _allowedCidrs = [];
    private readonly HashSet<IPAddress> _allowedIps = [];

    public RadminNetworkHelper(IConfiguration configuration)
    {
        var section = configuration.GetSection("NetworkSecurity");
        _enforceRadminOnly = section.GetValue("EnforceRadminOnly", true);

        foreach (var cidr in section.GetSection("AllowedCidrs").Get<string[]>() ?? ["26.0.0.0/8"])
        {
            if (TryParseCidr(cidr, out var parsed))
            {
                _allowedCidrs.Add(parsed);
            }
        }

        foreach (var ipStr in section.GetSection("AllowedIps").Get<string[]>() ?? [])
        {
            if (IPAddress.TryParse(ipStr, out var ip))
            {
                _allowedIps.Add(NormalizeIp(ip));
            }
        }

        // Auto-detect local Radmin VPN interface subnet if present
        foreach (var radminIp in GetLocalRadminIps())
        {
            _allowedIps.Add(radminIp);
        }
    }

    public bool EnforceRadminOnly => _enforceRadminOnly;

    public bool IsAllowed(IPAddress? remoteIp)
    {
        if (!_enforceRadminOnly) return true;
        if (remoteIp is null) return false;

        var ip = NormalizeIp(remoteIp);

        // Always allow local host machine ("máy của tôi")
        if (IPAddress.IsLoopback(ip)) return true;

        if (_allowedIps.Contains(ip)) return true;

        foreach (var (network, prefixLength) in _allowedCidrs)
        {
            if (IsInSubnet(ip, network, prefixLength))
            {
                return true;
            }
        }

        return false;
    }

    public static List<IPAddress> GetLocalRadminIps()
    {
        var result = new List<IPAddress>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;

                var isRadminAdapter =
                    ni.Name.Contains("Radmin", StringComparison.OrdinalIgnoreCase) ||
                    ni.Description.Contains("Radmin", StringComparison.OrdinalIgnoreCase);

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var bytes = ua.Address.GetAddressBytes();
                    // Radmin VPN uses 26.0.0.0/8 by default
                    if (isRadminAdapter || bytes[0] == 26)
                    {
                        result.Add(ua.Address);
                    }
                }
            }
        }
        catch
        {
            // Ignore network enumeration errors
        }

        return result;
    }

    public static IPAddress NormalizeIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            return ip.MapToIPv4();
        }
        return ip;
    }

    private static bool TryParseCidr(string cidr, out (IPAddress Network, int PrefixLength) result)
    {
        result = default;
        var parts = cidr.Split('/', StringSplitOptions.TrimEntries);
        if (parts.Length != 2) return false;
        if (!IPAddress.TryParse(parts[0], out var ip)) return false;
        if (!int.TryParse(parts[1], out var prefix)) return false;
        if (ip.AddressFamily == AddressFamily.InterNetwork && prefix is < 0 or > 32) return false;
        if (ip.AddressFamily == AddressFamily.InterNetworkV6 && prefix is < 0 or > 128) return false;
        result = (NormalizeIp(ip), prefix);
        return true;
    }

    private static bool IsInSubnet(IPAddress address, IPAddress network, int prefixLength)
    {
        if (address.AddressFamily != network.AddressFamily) return false;

        var addrBytes = address.GetAddressBytes();
        var netBytes = network.GetAddressBytes();

        int fullBytes = prefixLength / 8;
        int remainingBits = prefixLength % 8;

        for (int i = 0; i < fullBytes; i++)
        {
            if (addrBytes[i] != netBytes[i]) return false;
        }

        if (remainingBits > 0)
        {
            int mask = 0xFF << (8 - remainingBits);
            if ((addrBytes[fullBytes] & mask) != (netBytes[fullBytes] & mask)) return false;
        }

        return true;
    }
}
