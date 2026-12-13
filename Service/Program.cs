using System.ServiceProcess;
using System.Text.Json;
using System.Net;

namespace IscsiBridgeWin;
internal static class Program
{
    static readonly object LogLock=new();
    public static void Log(string message)
    {
        lock(LogLock)
        {
            try
            {
                Directory.CreateDirectory(Config.DirectoryPath);
                string path=Path.Combine(Config.DirectoryPath,"service.log");
                if(File.Exists(path)&&new FileInfo(path).Length>4*1024*1024)File.Move(path,path+".old",true);
                File.AppendAllText(path,DateTimeOffset.Now.ToString("O")+" "+message+Environment.NewLine);
            }
            catch {}
        }
    }
    static int Main(string[] args)
    {
        try
        {
            switch(args.FirstOrDefault())
            {
                case "--list":
                    foreach(var d in Storage.Scan(Console.WriteLine))
                        Console.WriteLine($"{d.Kind,-8} {d.Description} | {d.Name} | {d.Reason}");
                    return 0;
                case "--diagnose":
                    Storage.Scan(Console.WriteLine);
                    return 0;
                case "--trace":
                    if(args.Length!=2 || (args[1]!="on"&&args[1]!="off"))throw new ArgumentException("--trace on|off");
                    var traceConfig=Config.Load();
                    traceConfig.TraceScsi=args[1]=="on";
                    Config.Save(traceConfig);
                    Console.WriteLine("SCSI trace setting saved. Restart iSCSI-Bridge-Win after disconnecting clients.");
                    return 0;
                case "--configure":
                    if(args.Length<2)throw new ArgumentException("--configure <comma-separated local IPs|*> [client IPs/CIDRs/netmasks|*]");
                    var old=Config.Load(validateNetwork:false);
                    NetworkSettings.Apply(args[1],old.Port,old.AllowPublicNetwork,args.Skip(2));
                    return 0;
                case "--configure-network":
                    if(args.Length<4||(args[3]!="private"&&args[3]!="all"))throw new ArgumentException("--configure-network <comma-separated local IPs|*> <port> <private|all> [client IPs/CIDRs/netmasks|*]");
                    NetworkSettings.Apply(args[1],int.Parse(args[2]),args[3]=="all",args.Skip(4));
                    return 0;
                case "--configure-network-if":
                    if(args.Length<5||(args[4]!="private"&&args[4]!="all"))throw new ArgumentException("--configure-network-if <revision> <bindings> <port> <private|all> [clients...]");
                    NetworkSettings.Apply(args[2],int.Parse(args[3]),args[4]=="all",args.Skip(5),args[1]);
                    return 0;
                case "--apply-mappings":
                    if(args.Length<2)throw new ArgumentException("--apply-mappings <revision> [target IQNs...]");
                    MappingStore.ApplySelection(args[1],args.Skip(2));
                    Console.WriteLine("Device mappings saved.");
                    return 0;
                case "--configure-security-stdin":
                    var update=JsonSerializer.Deserialize<SecurityUpdate>(Console.In.ReadToEnd())??throw new ArgumentException("Missing security settings.");
                    NetworkSettings.ApplySecurity(update);
                    return 0;
                case "--remove-firewall":
                    NetworkSettings.RemoveFirewall();return 0;
                case "--init":
                    if(!File.Exists(Config.FilePath))Config.Save(new());
                    else MappingStore.PublishNetwork(Config.Load(validateNetwork:false));
                    return 0;
                case "--console":
                    using(var stop=new CancellationTokenSource())
                    {
                        Console.CancelKeyPress+=(s,e)=>{e.Cancel=true;stop.Cancel();};
                        var consoleConfig=Config.Load();
                        if(consoleConfig.Security.IpsecMode!="Off")throw new IOException("Required IPsec is supported only through the installed Windows service; console mode will not bypass the policy.");
                        try {new TargetServer(consoleConfig).Run(stop.Token).GetAwaiter().GetResult();}
                        catch(OperationCanceledException){}
                    }
                    return 0;
                case "--self-test":
                    using(var m=new MemoryStream())
                    {
                        Pdu p=new();p.H[0]=0x24;p.Set(16,0x12345678);p.Text(["TargetName=test"]);
                        p.Send(m,CancellationToken.None).GetAwaiter().GetResult();
                        if(m.Length!=64)throw new Exception("PDU length");
                        m.Position=0;
                        var q=Pdu.Read(m,CancellationToken.None).GetAwaiter().GetResult();
                        if(q.Op!=0x24||q.Get(16)!=0x12345678||q.Keys()["TargetName"]!="test")throw new Exception("PDU round trip");
                    }
                    Console.WriteLine("PDU self-test passed");
                    foreach(var test in new (string Kind,uint? Bus,uint? Adapter,bool Offline,bool Expected)[]
                    {
                        ("Disk",11,8,true,false),  // SATA behind RAID
                        ("Disk",11,8,false,false),
                        ("Disk",11,10,true,false), // SATA behind SAS HBA
                        ("Disk",11,11,true,false), // native SATA
                        ("Disk",11,11,false,false),
                        ("Disk",11,10,false,false),
                        ("Disk",3,10,true,false), // ATA behind SAS
                        ("Disk",11,1,true,false), // SATA behind SCSI
                        ("Disk",11,null,true,false),
                        ("Disk",10,10,true,true),
                        ("Disk",10,10,false,false),
                        ("Disk",1,1,true,true),
                        ("Disk",1,1,false,false),
                        ("Tape",10,10,false,true),
                        ("Changer",1,1,false,true),
                        ("Tape",11,11,true,false),
                        ("Disk",17,8,true,false), // NVMe behind RAID
                        ("Disk",7,7,true,false),  // USB
                        ("Disk",9,9,true,false),  // recursive iSCSI
                        ("Disk",8,8,true,false),  // unknown RAID volume
                        ("Disk",null,8,true,false),
                        ("Disk",null,10,true,true),
                        ("Disk",null,10,false,false)
                    })
                    {
                        if(Storage.IsEligible(test.Kind,test.Bus,test.Adapter,test.Offline)!=test.Expected)
                            throw new Exception($"Storage eligibility regression: {test}");
                    }
                    Console.WriteLine("Storage eligibility self-tests passed");
                    string named=Storage.TargetName("Tape","QUANTUM","ULTRIUM 5","EXAMPLE0001","","device-path");
                    if(!named.StartsWith("iqn.2026-12.local.iscsitargets:tape.quantum.ultrium-5.example0001.")||
                        !named.EndsWith(Storage.LegacyName("device-path").Split(':')[1])||
                        named==Storage.TargetName("Tape","QUANTUM","ULTRIUM 5","EXAMPLE0001","","other-path"))
                        throw new Exception("Readable target IQN regression");
                    string longName=Storage.TargetName(new string('K',300),new string('V',300),new string('M',300),new string('S',300),"","path");
                    if(longName.Length>223||longName.Any(ch=>!(char.IsAsciiLetterOrDigit(ch)||ch is ':' or '.' or '-'))||
                        longName!=longName.ToLowerInvariant())throw new Exception("IQN syntax/length regression");
                    byte[] idDescriptor=new byte[36];
                    BitConverter.GetBytes(36u).CopyTo(idDescriptor,4);
                    BitConverter.GetBytes(1u).CopyTo(idDescriptor,8);
                    BitConverter.GetBytes(1u).CopyTo(idDescriptor,12);
                    BitConverter.GetBytes(3u).CopyTo(idDescriptor,16);
                    BitConverter.GetBytes((ushort)8).CopyTo(idDescriptor,20);
                    Convert.FromHexString("500123456789ABCD").CopyTo(idDescriptor,28);
                    string vpd=Storage.VpdIdentifier(idDescriptor);
                    if(vpd!="naa-500123456789abcd"||
                        !Storage.TargetName("Disk","Vendor","Model","",vpd,"path").Contains(".naa-500123456789abcd.")||
                        Storage.VpdIdentifier(idDescriptor[..30])!="")throw new Exception("VPD identifier fallback regression");
                    if(!Storage.TargetName("Tape","","","","","path").Contains(".no-serial."))throw new Exception("Missing identity fallback");
                    Console.WriteLine("Readable IQN and VPD fallback self-tests passed");
                    TargetServer.TestDiscovery().GetAwaiter().GetResult();
                    Console.WriteLine("Discovery login/SendTargets socket self-test passed");
                    TargetServer.TestExclusiveLogin().GetAwaiter().GetResult();
                    Console.WriteLine("Exclusive acquisition, rejection and release socket self-tests passed");
                    TargetServer.TestIdleTimeout().GetAwaiter().GetResult();
                    Console.WriteLine("Idle heartbeat and timeout release tests passed for tape, disk and changer");
                    ChapLogin.Test();
                    SecurityOptions.TestProtection();
                    TargetServer.TestChapSocket().GetAwaiter().GetResult();
                    Console.WriteLine("CHAP challenge, mutual authentication and downgrade rejection tests passed");
                    NetworkPolicy.Test();
                    TargetServer.TestNetworkListeners().GetAwaiter().GetResult();
                    Console.WriteLine("Network binding and exact client/firewall scope tests passed");
                    MappingStore.Test();
                    TargetServer.TestMappingRevocation().GetAwaiter().GetResult();
                    Console.WriteLine("Registry mapping persistence and live revocation self-tests passed");
                    TargetServer.TestTapeTransfers().GetAwaiter().GetResult();
                    Console.WriteLine("Large tape transfer and residual socket self-tests passed");
                    return 0;
                case null:
                    ServiceBase.Run(new WindowsService());return 0;
                default:
                    Console.Error.WriteLine("Options: --list, --diagnose, --configure, --configure-network, --remove-firewall, --trace on|off, --init, --console, --self-test");return 2;
            }
        }
        catch(Exception ex){Log(ex.ToString());Console.Error.WriteLine(ex);return 1;}
    }
}
internal sealed class WindowsService:ServiceBase
{
    CancellationTokenSource? stop;
    Task? worker;
    public WindowsService(){ServiceName="iSCSI-Bridge-Win";CanStop=true;AutoLog=false;}
    protected override void OnStart(string[] args)
    {
        var config=Config.Load(validateNetwork:false);
        MappingStore.PublishNetwork(config);
        NetworkPolicy.Validate(config);config.Security.Validate();
        var deadline=DateTime.UtcNow.AddSeconds(45);
        while(true)
        {
            var missing=NetworkPolicy.MissingAddresses(config);
            if(missing.Length==0)break;
            if(DateTime.UtcNow>=deadline)throw new IOException("Selected local IPs unavailable: "+string.Join(", ",missing.Select(a=>a.ToString())));
            RequestAdditionalTime(15000);
            Thread.Sleep(1000);
        }
        RequestAdditionalTime(90000);
        NetworkSettings.SyncFirewall(config);
        stop=new();
        worker=new TargetServer(config).Run(stop.Token);
        if(worker.IsCompleted)worker.GetAwaiter().GetResult();
        _=worker.ContinueWith(t=>
        {
            if(t.IsFaulted){Program.Log(t.Exception!.ToString());Environment.Exit(1);}
        },TaskScheduler.Default);
        Program.Log("Service started");
    }
    protected override void OnStop()
    {
        stop?.Cancel();
        try
        {
            while(worker!=null&&!worker.IsCompleted)
            {
                RequestAdditionalTime(15000);
                worker.Wait(TimeSpan.FromSeconds(10));
            }
            worker?.GetAwaiter().GetResult();
        }
        catch(AggregateException ex)when(ex.InnerExceptions.All(e=>e is OperationCanceledException)){}
        catch(OperationCanceledException){}
        Program.Log("Service stopped");
    }
}
