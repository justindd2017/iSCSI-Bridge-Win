using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace IscsiTargets;
internal static class NetworkPolicy
{
    internal static IPAddress Parse(string value)
    {
        if(!IPAddress.TryParse(value,out var ip))throw new ArgumentException("Invalid IP address: "+value);
        if(ip.IsIPv4MappedToIPv6)ip=ip.MapToIPv4();
        if(ip.Equals(IPAddress.Any)||ip.Equals(IPAddress.IPv6Any)||ip.Equals(IPAddress.Broadcast)||
            ip.IsIPv6Multicast||ip.IsIPv6LinkLocal||
            (ip.AddressFamily==AddressFamily.InterNetwork&&ip.GetAddressBytes()[0]>=224)||
            (ip.AddressFamily==AddressFamily.InterNetworkV6&&ip.ScopeId!=0))
            throw new ArgumentException("Use an explicit unicast IP address (not wildcard, multicast, or scoped IPv6): "+value);
        return ip;
    }
    internal static void Validate(Config c)
    {
        var bind=Parse(c.BindAddress);
        if(c.Port<1||c.Port>65535)throw new ArgumentException("Invalid TCP port");
        foreach(var value in c.AllowedClients)
        {
            var ip=Parse(value);
            if(ip.AddressFamily!=bind.AddressFamily||IPAddress.IsLoopback(ip))
                throw new ArgumentException("Remote initiator addresses must be non-loopback and match the selected local IP version.");
        }
        if(IPAddress.IsLoopback(bind)&&c.AllowedClients.Length>0)throw new ArgumentException("Choose a network interface to authorize remote initiators.");
    }
    internal static (IPAddress Address,string Label)[] Interfaces()
    {
        var rows=new List<(IPAddress,string)>{(IPAddress.Loopback,"Local only (127.0.0.1)"),(IPAddress.IPv6Loopback,"Local only (::1)")};
        foreach(var nic in NetworkInterface.GetAllNetworkInterfaces().Where(n=>n.OperationalStatus==OperationalStatus.Up&&n.NetworkInterfaceType!=NetworkInterfaceType.Loopback))
            foreach(var address in nic.GetIPProperties().UnicastAddresses)
            {
                IPAddress ip;
                try{ip=Parse(address.Address.ToString());}catch(ArgumentException){continue;}
                if(!IPAddress.IsLoopback(ip)&&!rows.Any(r=>r.Item1.Equals(ip)))rows.Add((ip,$"{nic.Name} — {ip}"));
            }
        return rows.ToArray();
    }
    internal static IPAddress[] ListenAddresses(Config c)
    {
        var ip=Parse(c.BindAddress);
        return IPAddress.IsLoopback(ip)?[ip]:[ip,ip.AddressFamily==AddressFamily.InterNetwork?IPAddress.Loopback:IPAddress.IPv6Loopback];
    }
    internal static bool ClientAllowed(Config c,IPAddress address)
    {
        if(address.IsIPv4MappedToIPv6)address=address.MapToIPv4();
        return IPAddress.IsLoopback(address)||c.AllowedClients.Any(a=>Parse(a).Equals(address));
    }
    internal static string[] RemoteScope(Config c)=>IPAddress.IsLoopback(Parse(c.BindAddress))?[]:
        c.AllowedClients.Select(a=>Parse(a).ToString()).Distinct().ToArray();
    internal static int Profiles(Config c)=>c.AllowPublicNetwork?7:3; // Domain=1, Private=2, Public=4.
    internal static void Test()
    {
        var c=new Config{BindAddress="192.0.2.10",AllowedClients=["192.0.2.20"]};
        Validate(c);
        if(!ListenAddresses(c).SequenceEqual(new[]{IPAddress.Parse(c.BindAddress),IPAddress.Loopback})||
            !ClientAllowed(c,IPAddress.Parse("192.0.2.20"))||ClientAllowed(c,IPAddress.Parse("192.0.2.21"))||
            !ClientAllowed(c,IPAddress.Loopback)||!RemoteScope(c).SequenceEqual(c.AllowedClients)||Profiles(c)!=3)
            throw new Exception("IPv4 network policy");
        c.AllowPublicNetwork=true;if(Profiles(c)!=7)throw new Exception("Public profile selection");
        c.BindAddress="2001:db8::10";c.AllowedClients=["2001:db8::20"];Validate(c);
        if(!ListenAddresses(c).Contains(IPAddress.IPv6Loopback)||!ClientAllowed(c,IPAddress.Parse("2001:0db8:0:0:0:0:0:20")))
            throw new Exception("IPv6 network policy");
        foreach(string bad in new[]{"0.0.0.0","::","224.0.0.1","fe80::1%1","255.255.255.255","*"})
        {
            bool rejected=false;try{Parse(bad);}catch(ArgumentException){rejected=true;}
            if(!rejected)throw new Exception("Unsafe bind accepted: "+bad);
        }
        c=new();Validate(c);if(RemoteScope(c).Length!=0||ListenAddresses(c).Length!=1)throw new Exception("Loopback policy");
    }
}
