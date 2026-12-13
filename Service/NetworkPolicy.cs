using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace IscsiBridgeWin;
internal static class NetworkPolicy
{
    internal static IPAddress Parse(string value)
    {
        if(!IPAddress.TryParse(value.Trim(),out var ip))throw new ArgumentException("Invalid IP address: "+value);
        if(ip.IsIPv4MappedToIPv6)ip=ip.MapToIPv4();
        if(ip.Equals(IPAddress.Any)||ip.Equals(IPAddress.IPv6Any)||ip.Equals(IPAddress.Broadcast)||
            ip.IsIPv6Multicast||(ip.AddressFamily==AddressFamily.InterNetwork&&ip.GetAddressBytes()[0]>=224))
            throw new ArgumentException("Use a unicast IP address: "+value);
        if(ip.AddressFamily==AddressFamily.InterNetworkV6&&ip.ScopeId!=0&&!ip.IsIPv6LinkLocal)
            throw new ArgumentException("IPv6 scope IDs are only supported for link-local addresses: "+value);
        return ip;
    }
    static IPAddress Unscoped(IPAddress ip)=>ip.AddressFamily==AddressFamily.InterNetworkV6?new IPAddress(ip.GetAddressBytes()):ip;
    internal sealed record ClientNetwork(IPAddress Address,int Prefix)
    {
        internal int Width=>Address.GetAddressBytes().Length*8;
        internal bool Contains(IPAddress ip)
        {
            if(ip.IsIPv4MappedToIPv6)ip=ip.MapToIPv4();
            if(ip.AddressFamily!=Address.AddressFamily)return false;
            var bytes=ip.GetAddressBytes();var network=Address.GetAddressBytes();
            for(int i=0;i<bytes.Length;i++)
            {
                int bits=Math.Clamp(Prefix-i*8,0,8);
                int mask=(0xff<<(8-bits))&0xff;
                if((bytes[i]&mask)!=(network[i]&mask))return false;
            }
            return true;
        }
        internal string Canonical=>Prefix==Width?Address.ToString():$"{Address}/{Prefix}";
        // INetFwRule accepts dotted IPv4 subnet masks and numeric IPv6 prefixes.
        internal string Firewall=>Prefix==Width?Address.ToString():Address.AddressFamily==AddressFamily.InterNetwork
            ?$"{Address}/{new IPAddress(Mask(4,Prefix))}":$"{Address}/{Prefix}";
    }
    static byte[] Mask(int length,int prefix)
    {
        var mask=new byte[length];
        for(int i=0;i<length;i++)mask[i]=(byte)((0xff<<(8-Math.Clamp(prefix-i*8,0,8)))&0xff);
        return mask;
    }
    internal static ClientNetwork ParseClient(string value)
    {
        var parts=value.Trim().Split('/');
        if(parts.Length>2||!IPAddress.TryParse(parts[0],out var ip))
            throw new ArgumentException("Invalid initiator IP or network: "+value);
        bool mapped=ip.IsIPv4MappedToIPv6;
        if(mapped)
        {
            if(parts.Length>1)throw new ArgumentException("Use IPv4 CIDR for IPv4-mapped IPv6 networks: "+value);
            ip=ip.MapToIPv4();
        }
        if(ip.AddressFamily==AddressFamily.InterNetworkV6&&ip.ScopeId!=0)
            throw new ArgumentException("Remote IPv6 addresses must omit zone IDs; select the local interface separately: "+value);
        int width=ip.GetAddressBytes().Length*8,prefix=width;
        if(parts.Length==2)
        {
            if(int.TryParse(parts[1],System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out int n))
                prefix=n;
            else if(width==32&&IPAddress.TryParse(parts[1],out var netmask)&&netmask.AddressFamily==AddressFamily.InterNetwork&&parts[1].Split('.').Length==4)
            {
                prefix=0;bool zero=false;
                foreach(byte b in netmask.GetAddressBytes())
                    for(int bit=7;bit>=0;bit--)
                    {
                        if((b&(1<<bit))==0)zero=true;
                        else if(zero)throw new ArgumentException("Noncontiguous IPv4 netmask: "+value);
                        else prefix++;
                    }
            }
            else throw new ArgumentException("Invalid network prefix or netmask: "+value);
        }
        if(prefix<0||prefix>width)throw new ArgumentException("Network prefix out of range: "+value);
        if(parts.Length==1)Parse(ip.ToString());
        var bytes=ip.GetAddressBytes();var mask=Mask(bytes.Length,prefix);
        for(int i=0;i<bytes.Length;i++)bytes[i]&=mask[i];
        return new(new IPAddress(bytes),prefix);
    }
    internal static IPAddress[] SelectedAddresses(Config c)=>
        (c.BindAddresses??[c.BindAddress]).Select(Parse).Distinct().ToArray();
    internal static bool HasRemoteBinding(Config c)=>c.BindAllInterfaces||SelectedAddresses(c).Any(a=>!IPAddress.IsLoopback(a));
    internal static void Validate(Config c)
    {
        if(c.Port<1||c.Port>65535)throw new ArgumentException("Invalid TCP port");
        if(!c.BindAllInterfaces&&SelectedAddresses(c).Length==0)throw new ArgumentException("Select at least one local interface or all interfaces.");
        if(!c.BindAllInterfaces&&SelectedAddresses(c).Any(a=>a.IsIPv6LinkLocal&&a.ScopeId==0))
            throw new ArgumentException("A selected link-local IPv6 address requires its interface scope ID.");
        if(c.AllowedClients==null)throw new ArgumentException("Invalid initiator list");
        foreach(var value in c.AllowedClients)ParseClient(value);
        if(!HasRemoteBinding(c)&&(c.AllowAnyClient||c.AllowedClients.Length>0))
            throw new ArgumentException("Select a remote-capable binding before allowing remote initiators.");
    }
    internal static (IPAddress Address,string Label)[] Interfaces()
    {
        var rows=new List<(IPAddress,string)>{(IPAddress.Loopback,"Loopback (127.0.0.1)")};
        if(Socket.OSSupportsIPv6)rows.Add((IPAddress.IPv6Loopback,"Loopback (::1)"));
        foreach(var nic in NetworkInterface.GetAllNetworkInterfaces().Where(n=>n.OperationalStatus==OperationalStatus.Up&&n.NetworkInterfaceType!=NetworkInterfaceType.Loopback))
            foreach(var address in nic.GetIPProperties().UnicastAddresses)
            {
                IPAddress ip;
                try{ip=Parse(address.Address.ToString());}catch(ArgumentException){continue;}
                if(ip.IsIPv6LinkLocal&&ip.ScopeId==0)continue;
                if(!IPAddress.IsLoopback(ip)&&!rows.Any(r=>r.Item1.Equals(ip)))rows.Add((ip,$"{nic.Name} — {ip}"));
            }
        return rows.ToArray();
    }
    internal static IPAddress[] ListenAddresses(Config c)
    {
        if(c.BindAllInterfaces)return Socket.OSSupportsIPv6?[IPAddress.Any,IPAddress.IPv6Any]:[IPAddress.Any];
        var selected=SelectedAddresses(c);
        // Selected network addresses retain their corresponding loopback listener.
        return selected.Concat(selected.Select(a=>a.AddressFamily==AddressFamily.InterNetwork?IPAddress.Loopback:IPAddress.IPv6Loopback)).Distinct().ToArray();
    }
    internal static IPAddress[] MissingAddresses(Config c)=>c.BindAllInterfaces?[]:
        SelectedAddresses(c).Where(a=>!Interfaces().Any(i=>i.Address.Equals(a))).ToArray();
    internal static bool ClientAllowed(Config c,IPAddress address)
    {
        if(address.IsIPv4MappedToIPv6)address=address.MapToIPv4();
        return IPAddress.IsLoopback(address)||c.AllowAnyClient||c.AllowedClients.Any(a=>ParseClient(a).Contains(address));
    }
    internal static string[] RemoteScope(Config c)=>!HasRemoteBinding(c)?[]:c.AllowAnyClient?["*"]:
        c.AllowedClients.Select(a=>ParseClient(a).Firewall).Distinct().ToArray();
    internal static string LocalScope(Config c)=>c.BindAllInterfaces?"*":
        string.Join(",",SelectedAddresses(c).Where(a=>!IPAddress.IsLoopback(a)).Select(a=>Unscoped(a).ToString()).Distinct());
    internal static int Profiles(Config c)=>c.AllowPublicNetwork?7:3;
    internal static void Test()
    {
        var c=new Config{BindAddress="192.0.2.10",AllowedClients=["192.0.2.20"]};
        Validate(c);
        if(!ListenAddresses(c).SequenceEqual(new[]{IPAddress.Parse(c.BindAddress),IPAddress.Loopback})||
            !ClientAllowed(c,IPAddress.Parse("192.0.2.20"))||ClientAllowed(c,IPAddress.Parse("192.0.2.21"))||
            !ClientAllowed(c,IPAddress.Loopback)||!RemoteScope(c).SequenceEqual(c.AllowedClients)||Profiles(c)!=3)
            throw new Exception("Legacy IPv4 network policy");
        c.BindAddresses=["192.0.2.10","198.51.100.10","2001:db8::10"];
        c.AllowedClients=["192.0.2.197/255.255.255.128","2001:db8:1234::abcd/48","198.51.100.3"];
        Validate(c);
        if(ListenAddresses(c).Length!=5||LocalScope(c)!="192.0.2.10,198.51.100.10,2001:db8::10"||
            !RemoteScope(c).SequenceEqual(new[]{"192.0.2.128/255.255.255.128","2001:db8:1234::/48","198.51.100.3"})||
            !ClientAllowed(c,IPAddress.Parse("192.0.2.128"))||!ClientAllowed(c,IPAddress.Parse("192.0.2.255"))||
            ClientAllowed(c,IPAddress.Parse("192.0.2.127"))||!ClientAllowed(c,IPAddress.Parse("::ffff:192.0.2.200"))||
            !ClientAllowed(c,IPAddress.Parse("2001:db8:1234:ffff::1"))||ClientAllowed(c,IPAddress.Parse("2001:db8:1235::1"))||
            !ClientAllowed(c,IPAddress.Parse("198.51.100.3"))||ClientAllowed(c,IPAddress.Parse("198.51.100.4")))
            throw new Exception("Multiple bindings and mixed IPv4/IPv6 CIDR policy");
        c.BindAllInterfaces=true;c.AllowAnyClient=true;c.AllowPublicNetwork=true;Validate(c);
        if(!ListenAddresses(c).Contains(IPAddress.Any)||(Socket.OSSupportsIPv6&&!ListenAddresses(c).Contains(IPAddress.IPv6Any))||
            LocalScope(c)!="*"||!RemoteScope(c).SequenceEqual(new[]{"*"})||Profiles(c)!=7||
            !ClientAllowed(c,IPAddress.Parse("203.0.113.42"))||!ClientAllowed(c,IPAddress.Parse("2001:db8:ffff::1")))
            throw new Exception("All interfaces / any client");
        c.AllowAnyClient=false;c.AllowedClients=["0.0.0.0/0"];Validate(c);
        if(!ClientAllowed(c,IPAddress.Parse("203.0.113.42"))||ClientAllowed(c,IPAddress.Parse("2001:db8::1")))
            throw new Exception("IPv4 /0 family boundary");
        c.AllowedClients=["::/0"];
        if(ClientAllowed(c,IPAddress.Parse("203.0.113.42"))||!ClientAllowed(c,IPAddress.Parse("2001:db8::1")))
            throw new Exception("IPv6 /0 family boundary");
        foreach(string bad in new[]{"192.0.2.1/33","2001:db8::1/129","192.0.2.1/255.0.255.0","*","192.0.2.1/-1","fe80::1%2","::ffff:192.0.2.0/120","192.0.2.1/24/1"})
        {
            bool rejected=false;try{ParseClient(bad);}catch(ArgumentException){rejected=true;}
            if(!rejected)throw new Exception("Invalid client scope accepted: "+bad);
        }
        c=new();Validate(c);if(RemoteScope(c).Length!=0||ListenAddresses(c).Length!=1)throw new Exception("Loopback policy");
    }
}
