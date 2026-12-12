using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;

namespace IscsiTargets;
internal record Device(string Path,string Kind,string Name,string Description,bool Eligible,string Reason);
internal record ScsiResult(byte Status,byte[] Data,byte[] Sense,int Transferred)
{
    public static ScsiResult Error(byte key,byte asc)=>new(2,[],[0x70,0,key,0,0,0,0,10,0,0,0,0,asc,0,0,0,0,0],0);
}
internal static unsafe class Storage
{
    const int O_RDWR=2,O_EXCL=0x80,O_NONBLOCK=0x800,O_CLOEXEC=0x80000;
    const uint SG_IO=0x2285;
    [DllImport("libc",SetLastError=true)] static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path,int flags);
    [DllImport("libc",SetLastError=true)] static extern int ioctl(int fd,nuint request,SgIo* header);
    [StructLayout(LayoutKind.Sequential)]
    internal struct SgIo
    {
        public int InterfaceId,Direction;
        public byte CommandLength,MaxSenseLength;
        public ushort IovecCount;
        public uint TransferLength;
        public nint Data,Command,Sense;
        public uint Timeout,Flags;
        public int PackId;
        public nint User;
        public byte Status,MaskedStatus,MessageStatus,SenseWritten;
        public ushort HostStatus,DriverStatus;
        public int Residual;
        public uint Duration,Info;
    }
    // sg's O_EXCL does not lock st. Keep a separate non-rewinding tape handle as well.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<SafeFileHandle,SafeFileHandle> TapeLocks=new();
    const string Prefix="iqn.2026-12.local.iscsitargets:";
    static string ReadText(string path){try{return File.ReadAllText(path).Trim('\0',' ','\n','\r','\t');}catch(IOException){return "";}catch(UnauthorizedAccessException){return "";}}
    static byte[]? ReadBytes(string path){try{return File.ReadAllBytes(path);}catch(IOException){return null;}catch(UnauthorizedAccessException){return null;}}
    static string Real(string path)=>Directory.ResolveLinkTarget(path,true)?.FullName??Path.GetFullPath(path);
    static string[] Dirs(string path)=>Directory.Exists(path)?Directory.GetDirectories(path):[];
    internal static string LegacyName(string path)=>Prefix+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)))[..24].ToLowerInvariant();
    static string Part(string s,int limit)
    {
        var b=new StringBuilder();
        foreach(char ch in s.ToLowerInvariant())
        {
            if(char.IsAsciiLetterOrDigit(ch))b.Append(ch);
            else if(b.Length>0&&b[b.Length-1]!='-')b.Append('-');
            if(b.Length>=limit)break;
        }
        return b.ToString().Trim('-');
    }
    internal static string Serial(byte[]? p)
    {
        if(p==null||p.Length<4||p[1]!=0x80)return "";
        int length=BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(2));
        return length<=p.Length-4?Encoding.ASCII.GetString(p,4,length).Trim('\0',' '):"";
    }
    internal static string Vpd(byte[]? p)
    {
        if(p==null||p.Length<4||p[1]!=0x83)return "";
        int end=4+BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(2));
        if(end>p.Length)return "";
        List<(int,string)> ids=[];
        for(int i=4;i+4<=end;)
        {
            int n=p[i+3];if(i+4+n>end)break;
            int type=p[i+1]&15,association=(p[i+1]>>4)&3,code=p[i]&15;
            if(association==0&&n>0)
            {
                if(code==1&&type is 2 or 3)ids.Add((type==3?0:1,(type==3?"naa-":"eui-")+Convert.ToHexString(p.AsSpan(i+4,n)).ToLowerInvariant()));
                else if(type==1&&code is 2 or 3)ids.Add((2,"t10-"+Encoding.UTF8.GetString(p,i+4,n).Trim('\0',' ')));
            }
            i+=4+n;
        }
        return ids.OrderBy(x=>x.Item1).ThenBy(x=>x.Item2,StringComparer.Ordinal).Select(x=>x.Item2).FirstOrDefault()??"";
    }
    internal static string TargetName(string kind,string vendor,string model,string serial,string vpd,string identity)
    {
        string id=Part(serial,64);if(id.Length==0)id=Part(vpd,64);if(id.Length==0)id="no-serial";
        return Prefix+string.Join(".",new[]{Part(kind,12),Part(vendor,24),Part(model,48),id,LegacyName(identity)[Prefix.Length..]}.Where(x=>x.Length>0));
    }
    static string? TapeNode(string scsi)
    {
        foreach(string entry in Dirs("/sys/class/scsi_tape"))
        {
            string name=Path.GetFileName(entry);
            if(!name.StartsWith("nst")||name.Length<=3||!name[3..].All(char.IsAsciiDigit))continue;
            try{if(Real(entry+"/device")==scsi&&File.Exists("/dev/"+name))return "/dev/"+name;}catch(IOException){}
        }
        return null;
    }
    static bool IsSas(string scsi)
    {
        string hctl=Path.GetFileName(scsi);
        string host=hctl.Split(':')[0];
        if(!host.All(char.IsAsciiDigit)||host.Length==0)return false;
        string driver=ReadText("/sys/class/scsi_host/host"+host+"/proc_name");
        return Directory.Exists("/sys/class/sas_host/host"+host)||driver is "mpt3sas" or "mpt2sas" or "mptsas";
    }
    public static List<Device> Scan(Action<string>? diagnostic=null)
    {
        List<Device> list=[];
        foreach(string entry in Dirs("/sys/class/scsi_generic"))
        {
            try
            {
                string name=Path.GetFileName(entry),node="/dev/"+name,scsi=Real(entry+"/device");
                string type=ReadText(scsi+"/type");
                if(type!="1"){diagnostic?.Invoke($"{node}: excluded peripheral type {type} (QNAP tape-only build)");continue;}
                string vendor=ReadText(scsi+"/vendor"),model=ReadText(scsi+"/model");
                string serial=Serial(ReadBytes(scsi+"/vpd_pg80")),vpd=Vpd(ReadBytes(scsi+"/vpd_pg83"));
                string identity=Path.GetFileName(scsi)+"|"+vpd+"|"+serial;
                string iqn=TargetName("Tape",vendor,model,serial,vpd,identity);
                bool sas=IsSas(scsi),exists=File.Exists(node),tape=TapeNode(scsi)!=null;
                bool eligible=sas&&exists&&tape;
                string reason=eligible?"Available; explicit IQN allowlist required":!sas?"SAS HBA not confirmed":!exists?"Missing sg node":"Missing non-rewinding tape node (st driver required)";
                list.Add(new(node,"Tape",iqn,(vendor+" "+model+" "+serial).Trim(),eligible,reason));
                diagnostic?.Invoke($"{node} {Path.GetFileName(scsi)} {vendor} {model} {serial}: {reason}; {iqn}");
            }
            catch(IOException ex){diagnostic?.Invoke($"{entry}: {ex.Message}");}
        }
        return list;
    }
    static SafeFileHandle Open(string path,int flags)
    {
        int fd=open(path,flags|O_RDWR|O_NONBLOCK|O_CLOEXEC);
        if(fd<0){int errno=Marshal.GetLastWin32Error();throw new IOException($"Exclusive open {path}: errno={errno} ({new Win32Exception(errno).Message})");}
        return new SafeFileHandle((nint)fd,true);
    }
    public static SafeFileHandle OpenExclusive(Device d)
    {
        // Recheck identity before opening; refuse reenumeration or unsupported paths.
        var current=Scan().FirstOrDefault(x=>x.Path==d.Path&&x.Name==d.Name&&x.Eligible);
        if(current==null)throw new IOException("Physical tape identity or eligibility changed");
        string scsi=Real("/sys/class/scsi_generic/"+Path.GetFileName(d.Path)+"/device");
        string tape=TapeNode(scsi)??throw new IOException("Missing non-rewinding tape node");
        var sg=Open(d.Path,O_EXCL);
        try
        {
            var st=Open(tape,O_EXCL);
            if(!TapeLocks.TryAdd(sg,st)){st.Dispose();throw new IOException("Duplicate tape claim");}
            return sg;
        }
        catch{sg.Dispose();throw;}
    }
    public static void CloseExclusive(SafeFileHandle sg)
    {
        if(TapeLocks.TryRemove(sg,out var st))st.Dispose();
        sg.Dispose();
    }
    public static ScsiResult Execute(Device d,SafeFileHandle h,byte[] cdb,bool read,bool write,byte[] payload,int expected)
    {
        if(cdb[0]==0xA0&&read)
        {
            byte[] luns=new byte[16];luns[3]=8;
            int n=(int)Math.Min((uint)Math.Min(expected,16),BinaryPrimitives.ReadUInt32BigEndian(cdb.AsSpan(6,4)));
            return new(0,luns[..n],[],n);
        }
        byte[] buffer=write?payload:new byte[expected];
        byte[] sense=new byte[252];
        fixed(byte* data=buffer,cmd=cdb,sb=sense)
        {
            SgIo io=new(){InterfaceId='S',Direction=read?-3:write?-2:-1,
                CommandLength=(byte)((cdb[0]>>5) switch{0=>6,1 or 2=>10,4=>16,5=>12,_=>16}),
                MaxSenseLength=252,TransferLength=(uint)expected,Data=(nint)data,Command=(nint)cmd,Sense=(nint)sb,Timeout=180000};
            if(ioctl(h.DangerousGetHandle().ToInt32(),SG_IO,&io)<0)
            {
                Program.Log($"SG_IO failed: {d.Path}, CDB={Convert.ToHexString(cdb)}, errno={Marshal.GetLastWin32Error()}");
                return ScsiResult.Error(4,0x44);
            }
            if(io.HostStatus!=0||(io.DriverStatus&15) is not (0 or 8))
            {
                Program.Log($"SG_IO transport failure: host={io.HostStatus:X}, driver={io.DriverStatus:X}");
                return ScsiResult.Error(4,0x44);
            }
            int actual=(int)Math.Clamp((long)expected-io.Residual,0,int.MaxValue);
            return new(io.Status,read?buffer[..Math.Min(expected,actual)]:[],sense[..Math.Min((int)io.SenseWritten,sense.Length)],actual);
        }
    }
    internal static void Test()
    {
        if(Marshal.SizeOf<SgIo>()!=88||Marshal.OffsetOf<SgIo>(nameof(SgIo.Residual)).ToInt32()!=72)throw new Exception("SG_IO x64 ABI");
        if(Serial([1,0x80,0,3,65,66,67])!="ABC"||Serial([1,0x80,0,4,65])!="")throw new Exception("VPD serial parsing");
        if(Vpd([1,0x83,0,12,1,3,0,8,0x50,1,2,3,4,5,6,7])!="naa-5001020304050607")throw new Exception("VPD 83 parsing");
        if(!TargetName("Tape","QUANTUM","ULTRIUM 5","EXAMPLE0001","","id").Contains("tape.quantum.ultrium-5.example0001."))throw new Exception("IQN");
    }
}
