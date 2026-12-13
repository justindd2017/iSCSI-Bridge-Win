using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Buffers.Binary;

namespace IscsiTargets;
// Linux x86-64 UAPI: attach mandatory transport ESP templates to bridge TCP
// sockets only. The NAS administrator must provision compatible IKE/ESP SAs.
// No global VPN, routing or QuFirewall changes.
internal static class IpsecPolicy
{
    [DllImport("libc",SetLastError=true)]
    static extern int setsockopt(int fd,int level,int option,byte[] value,uint size);
    internal static byte[] Policy(bool ipv6,byte direction)
    {
        byte[] b=new byte[232]; // xfrm_userpolicy_info (168) + xfrm_user_tmpl (64)
        ushort family=(ushort)(ipv6?10:2); // Linux AF_INET6 / AF_INET
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(40),family);
        b[44]=6; // TCP
        for(int i=56;i<88;i++)b[i]=255; // unlimited byte/packet lifetimes
        b[160]=direction; // IN=0, OUT=1
        b[188]=50; // ESP
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(192),family);
        b[216]=0; // transport, mandatory template (optional=0)
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(220),uint.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(224),(1u<<12)|(1u<<18)|(1u<<19)|(1u<<20)); // AES CBC/GCM
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(228),uint.MaxValue);
        return b;
    }
    internal static void Require(Socket socket)
    {
        if(RuntimeInformation.ProcessArchitecture!=Architecture.X64)throw new PlatformNotSupportedException("IPsec policy requires Linux x64");
        bool ipv6=socket.AddressFamily==AddressFamily.InterNetworkV6;
        foreach(byte direction in new byte[]{0,1})
        {
            var bytes=Policy(ipv6,direction);
            if(setsockopt(socket.Handle.ToInt32(),ipv6?41:0,ipv6?35:17,bytes,(uint)bytes.Length)!=0)
                throw new IOException("Kernel refused required ESP socket policy; errno="+Marshal.GetLastWin32Error());
        }
    }
    internal static void TestLayout()
    {
        var b=Policy(true,1);
        if(b.Length!=232||b[40]!=10||b[44]!=6||b[160]!=1||b[188]!=50||b[192]!=10||b[218]!=0)
            throw new Exception("Linux XFRM policy ABI");
    }
}
