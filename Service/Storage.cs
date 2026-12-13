using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace IscsiBridgeWin;

internal record Device(string Path, string Kind, string Name, string Description, bool Eligible, string Reason, string? Address=null);
internal record ScsiResult(byte Status, byte[] Data, byte[] Sense, int Transferred)
{
    public static ScsiResult Error(byte key, byte asc) =>
        new(2, [], [0x70,0,key,0,0,0,0,10,0,0,0,0,asc,0,0,0,0,0],0);
}

internal static unsafe class Storage
{
    const uint Query = 0x2D1400, GetAttributes = 0x700F0, PassDirect = 0x4D014;
    const uint ReadWrite = 0xC0000000;
    [StructLayout(LayoutKind.Sequential)]
    struct InterfaceData { public uint Size; public Guid Class; public uint Flags; public nint Reserved; }
    [StructLayout(LayoutKind.Sequential)]
    struct Sptd
    {
        public ushort Length;
        public byte Status, Path, Target, Lun, CdbLength, SenseLength, Direction;
        public uint TransferLength, Timeout;
        public nint Buffer;
        public uint SenseOffset;
        public fixed byte Cdb[16];
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Packet { public Sptd Header; public fixed byte Sense[252]; }

    [DllImport("setupapi.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern nint SetupDiGetClassDevsW(ref Guid guid, nint enumerator, nint hwnd, uint flags);
    [DllImport("setupapi.dll", SetLastError=true)]
    static extern bool SetupDiEnumDeviceInterfaces(nint set, nint info, ref Guid guid, uint index, ref InterfaceData data);
    [DllImport("setupapi.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern bool SetupDiGetDeviceInterfaceDetailW(nint set, ref InterfaceData data, nint detail, uint length, out uint needed, nint info);
    [DllImport("setupapi.dll")]
    static extern bool SetupDiDestroyDeviceInfoList(nint set);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError=true)]
    static extern bool DeviceIoControl(SafeFileHandle handle, uint code, void* input, uint inputSize, void* output, uint outputSize, out uint returned, nint overlapped);

    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
    static extern uint QueryDosDeviceW(string? name, char[] target, uint size);
    static List<string> Aliases(string prefix)
    {
        for(int size=16384;size<=1048576;size*=2)
        {
            char[] buffer=new char[size];
            uint count=QueryDosDeviceW(null,buffer,(uint)size);
            if(count!=0)
                return new string(buffer,0,(int)count).Split('\0',StringSplitOptions.RemoveEmptyEntries)
                    .Where(n=>n.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)&&
                        n.Length>prefix.Length&&n[prefix.Length..].All(char.IsAsciiDigit))
                    .Select(n=>@"\\.\"+n).ToList();
            if(Marshal.GetLastWin32Error()!=122)break;
        }
        return [];
    }
    static string? Address(SafeFileHandle h)
    {
        byte* a=stackalloc byte[8];
        if(!DeviceIoControl(h,0x41018,null,0,a,8,out uint n,0)||n<8)return null;
        return $"{a[4]}:{a[5]}:{a[6]}:{a[7]}";
    }
    static List<string> Paths(Guid guid, Action<string>? diagnostic=null)
    {
        List<string> paths = [];
        nint set = SetupDiGetClassDevsW(ref guid, 0, 0, 0x12);
        if (set == -1) throw new Win32Exception();
        try
        {
            for(uint i=0;;i++)
            {
                InterfaceData d = new() { Size = (uint)Marshal.SizeOf<InterfaceData>() };
                if (!SetupDiEnumDeviceInterfaces(set,0,ref guid,i,ref d))
                {
                    if(Marshal.GetLastWin32Error()==259) break;
                    throw new Win32Exception();
                }
                SetupDiGetDeviceInterfaceDetailW(set,ref d,0,0,out uint size,0);
                if(size<8 || size>65536) {diagnostic?.Invoke($"Invalid detail size {size}, Win32={Marshal.GetLastWin32Error()}");continue;}
                nint p=Marshal.AllocHGlobal((int)size);
                try
                {
                    Marshal.WriteInt32(p,8); // Unicode x64 detail cbSize; string offset is 4.
                    if(SetupDiGetDeviceInterfaceDetailW(set,ref d,p,size,out _,0))
                    {
                        string? path=Marshal.PtrToStringUni(p+4);
                        if(path!=null) paths.Add(path);
                    }
                    else diagnostic?.Invoke($"Interface detail failed: Win32={Marshal.GetLastWin32Error()}");
                }
                finally { Marshal.FreeHGlobal(p); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return paths;
    }
    static byte[]? Property(SafeFileHandle h, uint property)
    {
        uint* q=stackalloc uint[3]; q[0]=property;q[1]=0;q[2]=0;
        byte[] result=new byte[4096];
        fixed(byte* p=result)
        {
            if(!DeviceIoControl(h,Query,q,12,p,(uint)result.Length,out uint n,0) || n<8) return null;
            return result[..(int)n];
        }
    }
    static string Field(byte[] b,int offset)
    {
        if(b.Length<offset+4) return "";
        uint start=BitConverter.ToUInt32(b,offset);
        if(start==0 || start>=b.Length) return "";
        int end=Array.IndexOf(b,(byte)0,(int)start);
        return Encoding.ASCII.GetString(b,(int)start,(end<0?b.Length:end)-(int)start).Trim();
    }
    const string IqnPrefix="iqn.2026-12.local.iscsitargets:";
    internal static string LegacyName(string path)=>IqnPrefix+
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())))[..24].ToLowerInvariant();
    // Windows exposes the cached SCSI VPD 83 identifiers through StorageDeviceIdProperty.
    // Select logical-unit IDs, never target-port IDs, and tolerate absent/invalid descriptors.
    internal static string VpdIdentifier(byte[]? b)
    {
        if(b==null||b.Length<12)return "";
        int size=(int)Math.Min((uint)b.Length,BitConverter.ToUInt32(b,4));
        uint count=BitConverter.ToUInt32(b,8);
        List<(int Priority,string Id)> ids=[];
        int offset=12;
        for(uint i=0;i<count&&offset<=size-16;i++)
        {
            uint code=BitConverter.ToUInt32(b,offset),type=BitConverter.ToUInt32(b,offset+4);
            int length=BitConverter.ToUInt16(b,offset+8),next=BitConverter.ToUInt16(b,offset+10);
            uint association=BitConverter.ToUInt32(b,offset+12);
            if(length>size-offset-16)break;
            if(association==0&&length>0&&code==1&&type is 2 or 3)
                ids.Add((type==3?0:1,(type==3?"naa-":"eui-")+Convert.ToHexString(b.AsSpan(offset+16,length)).ToLowerInvariant()));
            else if(association==0&&length>0&&type==1&&code is 2 or 3)
            {
                string id=Encoding.UTF8.GetString(b,offset+16,length).Trim('\0',' ');
                if(id.Length>0)ids.Add((2,"t10-"+id));
            }
            if(next==0||next<16+length||next>size-offset)break;
            offset+=next;
        }
        return ids.OrderBy(x=>x.Priority).ThenBy(x=>x.Id,StringComparer.Ordinal).Select(x=>x.Id).FirstOrDefault()??"";
    }
    static string NamePart(string value,int limit)
    {
        StringBuilder b=new();
        foreach(char c in value.ToLowerInvariant())
        {
            if(char.IsAsciiLetterOrDigit(c))b.Append(c);
            else if(b.Length>0&&b[b.Length-1]!='-')b.Append('-');
            if(b.Length>=limit)break;
        }
        return b.ToString().Trim('-');
    }
    internal static string TargetName(string kind,string vendor,string model,string serial,string vpdId,string path)
    {
        string k=NamePart(kind,12),v=NamePart(vendor,24),m=NamePart(model,48),s=NamePart(serial,64);
        if(s.Length==0)s=NamePart(vpdId,64);
        if(s.Length==0)s="no-serial";
        string suffix=LegacyName(path)[IqnPrefix.Length..];
        return IqnPrefix+string.Join(".",new[]{k,v,m,s,suffix}.Where(x=>x.Length!=0));
    }
    static bool Offline(SafeFileHandle h)
    {
        ulong* a=stackalloc ulong[2];
        return DeviceIoControl(h,GetAttributes,null,0,a,16,out uint n,0) && n>=16 && (a[1]&1)!=0;
    }
    static string BusName(uint? bus)=>bus switch
    {
        0=>"Unknown",1=>"SCSI",2=>"ATAPI",3=>"ATA",4=>"1394",5=>"SSA",6=>"Fibre Channel",7=>"USB",
        8=>"RAID",9=>"iSCSI",10=>"SAS",11=>"SATA",12=>"SD",13=>"MMC",14=>"Virtual",
        15=>"File-backed virtual",16=>"Storage Spaces",17=>"NVMe",null=>"Unavailable",_=>"Bus "+bus
    };
    // Only SCSI/SAS transport is supported; SATA is excluded even behind a SAS HBA.
    internal static bool SupportsTransport(string kind,uint? bus,uint? adapterBus) =>
        bus is 1 or 10 ||
        ((bus is null or 0) && adapterBus is 1 or 10);
    internal static bool IsEligible(string kind,uint? bus,uint? adapterBus,bool offline) =>
        SupportsTransport(kind,bus,adapterBus) && (kind!="Disk" || offline);
    public static List<Device> Scan(Action<string>? diagnostic=null, IEnumerable<Device>? reserved=null)
    {
        Device[] claims=(reserved??[]).ToArray();
        var claimedPaths=claims.Select(d=>d.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<Device> result=[];
        HashSet<string> addresses=new(claims.Where(d=>d.Address!=null).Select(d=>d.Address!),StringComparer.OrdinalIgnoreCase);
        foreach(var (suffix,kind,prefix) in new[]{("07","Disk","PhysicalDrive"),("0b","Tape","Tape"),("10","Changer","Changer")})
        {
            List<string> interfaces=Paths(Guid.Parse("53f563"+suffix+"-b6bf-11d0-94f2-00a0c91efb8b"),diagnostic);
            List<string> aliases=Aliases(prefix);
            diagnostic?.Invoke($"{kind}: {interfaces.Count} device interfaces, {aliases.Count} DOS device aliases");
            int acceptedInterfaces=claims.Count(d=>d.Kind==kind);
            bool interfaceAddressUnknown=claims.Any(d=>d.Kind==kind&&d.Address==null);
            foreach(var (path,alias) in interfaces.Select(p=>(p,false)).Concat(aliases.Select(p=>(p,true))))
            {
                if(claimedPaths.Contains(path))continue;
                using var metadata=CreateFileW(path,0,3,0,3,0,0);
                int openError=metadata.IsInvalid?Marshal.GetLastWin32Error():0;
                byte[]? d=metadata.IsInvalid?null:Property(metadata,0);
                int propertyError=d==null?Marshal.GetLastWin32Error():0;
                byte[]? adapter=metadata.IsInvalid?null:Property(metadata,1);
                byte[]? ids=null;
                string? address=metadata.IsInvalid?null:Address(metadata);
                bool offline=kind!="Disk"||(!metadata.IsInvalid&&Offline(metadata));
                // Tape/changer class drivers may require read/write access even for metadata.
                if(d==null||adapter==null||address==null||(kind=="Disk"&&!offline))
                {
                    using var rw=CreateFileW(path,ReadWrite,3,0,3,0,0);
                    if(!rw.IsInvalid)
                    {
                        d??=Property(rw,0);
                        if(d==null||Field(d,24).Length==0)ids=Property(rw,2);
                        adapter??=Property(rw,1);
                        address??=Address(rw);
                        if(kind=="Disk")offline=Offline(rw);
                    }
                    else diagnostic?.Invoke($"  {path}: read/write open Win32={Marshal.GetLastWin32Error()}");
                }
                uint? bus=d is {Length:>=36}?BitConverter.ToUInt32(d,28):null;
                uint? adapterBus=adapter is {Length:>=25}?adapter[24]:null;
                string description=d is {Length:>=36}?(Field(d,12)+" "+Field(d,16)+" "+Field(d,24)).Trim():path;
                bool supported=SupportsTransport(kind,bus,adapterBus);
                diagnostic?.Invoke($"  {path}: {description}; device bus={BusName(bus)}; adapter bus={BusName(adapterBus)}; SCSI address={address??"unavailable"}; offline={offline}; metadata open error={openError}; initial descriptor error={propertyError}");
                if(!supported)
                {
                    diagnostic?.Invoke("    Excluded: supported SCSI/SAS transport not confirmed.");
                    continue;
                }
                // Do not publish two IQNs for the same physical device through different names.
                if(alias && (interfaceAddressUnknown || (address==null && acceptedInterfaces>0)))
                {
                    diagnostic?.Invoke("    Alias cannot be safely deduplicated; skipped.");
                    continue;
                }
                if(address!=null && !addresses.Add(address))
                {
                    diagnostic?.Invoke("    Duplicate SCSI address; skipped.");
                    continue;
                }
                if(!alias){acceptedInterfaces++;interfaceAddressUnknown|=address==null;}
                string vendor=d==null?"":Field(d,12),model=d==null?"":Field(d,16),serial=d==null?"":Field(d,24);
                // No extra SCSI CDB is sent; use cached Windows properties for naming.
                if(serial.Length==0 && !metadata.IsInvalid)ids??=Property(metadata,2);
                string vpd=VpdIdentifier(ids);
                string name=TargetName(kind,vendor,model,serial,vpd,path);
                diagnostic?.Invoke($"    IQN: {name}");
                result.Add(new(path,kind,name,description,IsEligible(kind,bus,adapterBus,offline),
                    offline?"Available":"Disk must be offline (or attribute query failed)",address));
            }
        }
        diagnostic?.Invoke($"Discovery summary: {result.Count} confirmed SCSI/SAS devices, {result.Count(d=>d.Eligible)} eligible targets.");
        return result;
    }
    public static SafeFileHandle OpenExclusive(Device d)
    {
        // No shared-open fallback. Acquire the native class-device handle before login succeeds.
        var h=CreateFileW(d.Path,ReadWrite,0,0,3,0,0);
        if(h.IsInvalid)
        {
            int error=Marshal.GetLastWin32Error();h.Dispose();
            throw new Win32Exception(error,$"Exclusive open failed for {d.Path} (Win32={error}): {new Win32Exception(error).Message}");
        }
        try
        {
            if(d.Kind=="Disk" && !Offline(h))throw new IOException("Disk is not offline.");
            return h;
        }
        catch {h.Dispose();throw;}
    }
    public static ScsiResult Execute(Device d, SafeFileHandle h, byte[] cdb, bool read, bool write, byte[] payload, int expected)
    {
        if(d.Kind=="Disk" && !Offline(h)) return ScsiResult.Error(2,0x04);
        // REPORT LUNS describes the exported virtual target, not the physical bus.
        if(cdb[0]==0xA0 && read)
        {
            byte[] luns=new byte[16]; luns[3]=8;
            int allocation=(int)Math.Min((uint)expected,System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(cdb.AsSpan(6,4)));
            byte[] data=luns[..Math.Min(allocation,luns.Length)];
            return new(0,data,[],data.Length);
        }
        // Transparent SCSI bridge: do not impose an opcode or mode denylist.
        // The physical device and Windows storage driver determine command support.
        int length=expected;
        byte[]? caps=Property(h,1);
        uint max=caps is {Length:>=20}?BitConverter.ToUInt32(caps,8):0;
        uint pages=caps is {Length:>=20}?BitConverter.ToUInt32(caps,12):0;
        uint mask=caps is {Length:>=20}?BitConverter.ToUInt32(caps,16):0;
        ulong alignment=Math.Max((ulong)Environment.SystemPageSize,(ulong)mask+1);
        // Never split a tape record into multiple physical CDBs.
        if((max!=0&&(uint)length>max)||(pages!=0&&(ulong)length>(ulong)pages*(uint)Environment.SystemPageSize)||
            alignment>16*1024*1024||(alignment&(alignment-1))!=0)
        {
            Program.Log($"Adapter transfer limit: {d.Name}, requested={length}, max={max}, pages={pages}, alignmentMask={mask:X}");
            return ScsiResult.Error(5,0x24);
        }
        nuint allocated=(nuint)Math.Max(alignment,((ulong)length+alignment-1)/alignment*alignment);
        void* buffer=NativeMemory.AlignedAlloc(allocated,(nuint)alignment);
        if(buffer==null) throw new OutOfMemoryException();
        try
        {
            NativeMemory.Clear(buffer,allocated);
            if(write) payload.AsSpan().CopyTo(new Span<byte>(buffer,length));
            Packet p=default;
            p.Header.Length=(ushort)sizeof(Sptd);
            int group=cdb[0]>>5;
            p.Header.CdbLength=(byte)(group switch {0=>6,1 or 2=>10,4=>16,5=>12,_=>16});
            p.Header.SenseLength=252;
            p.Header.Direction=(byte)(read?1:write?0:2);
            p.Header.TransferLength=(uint)length;
            p.Header.Timeout=180;
            p.Header.Buffer=length==0?0:(nint)buffer;
            p.Header.SenseOffset=(uint)Marshal.OffsetOf<Packet>(nameof(Packet.Sense)).ToInt32();
            for(int i=0;i<16;i++) p.Header.Cdb[i]=cdb[i];
            if(!DeviceIoControl(h,PassDirect,&p,(uint)sizeof(Packet),&p,(uint)sizeof(Packet),out _,0))
            {
                int error=Marshal.GetLastWin32Error();
                Program.Log($"Pass-through failed: {d.Name}, CDB={Convert.ToHexString(cdb)}, requested={length}, Win32={error}, adapterMax={max}, pages={pages}");
                return ScsiResult.Error(4,0x44);
            }
            int actual=(int)Math.Min((uint)int.MaxValue,p.Header.TransferLength);
            byte[] sense=[];
            if(p.Header.Status==2)
            {
                int n=Math.Min((int)p.Header.SenseLength,252);
                if(n>=8) n=Math.Min(n,8+p.Sense[7]);
                sense=new ReadOnlySpan<byte>(p.Sense,n).ToArray();
            }
            byte[] data=read?new ReadOnlySpan<byte>(buffer,Math.Min(length,actual)).ToArray():[];
            return new(p.Header.Status,data,sense,actual);
        }
        finally {NativeMemory.AlignedFree(buffer);}
    }
}
