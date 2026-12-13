using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace IscsiTargets;
internal sealed class Config
{
    public string BindAddress {get;set;}="127.0.0.1";
    public string[]? BindAddresses {get;set;}
    public bool BindAllInterfaces {get;set;}
    public bool AllowAnyClient {get;set;}
    public bool AllowPublicNetwork {get;set;} // compatibility with shared network policy tests
    public bool RequireIpsec {get;set;}
    public SecurityOptions Security {get;set;}=new();
    public string AdminAddress {get;set;}="127.0.0.1";
    public int AdminPort {get;set;}=8448;
    public int Port {get;set;}=3261;
    public string[] AllowedClients {get;set;}=[];
    public string[] AllowedTargets {get;set;}=[];
    public string[] DisabledTargets {get;set;}=[];
    public bool TraceScsi {get;set;}=false;
    public int IdleProbeSeconds {get;set;}=30;
    public int ProbeTimeoutSeconds {get;set;}=15;
    public int IoTimeoutSeconds {get;set;}=30;
    public static string DirectoryPath=>Environment.GetEnvironmentVariable("ISCSI_TARGETS_CONFIG_DIR")??"/etc/config/IscsiTargetsQnap";
    public static string FilePath=>Path.Combine(DirectoryPath,"config.json");
    public static Config Load()
    {
        var c=File.Exists(FilePath)?JsonSerializer.Deserialize(File.ReadAllText(FilePath),ConfigJson.Default.Config)??throw new IOException("Invalid config"):new Config();
        if(c.Port<1||c.Port>65535||c.AllowedTargets==null||c.DisabledTargets==null||
           c.AllowedClients==null||
           c.IdleProbeSeconds<1||c.IdleProbeSeconds>3600||c.ProbeTimeoutSeconds<1||c.ProbeTimeoutSeconds>300||c.IoTimeoutSeconds<1||c.IoTimeoutSeconds>3600)
            throw new IOException("Invalid configuration");
        c.Validate();return c;
    }
    internal void Validate()
    {
        NetworkPolicy.Validate(this);Security.Validate();
        var admin=NetworkPolicy.Parse(AdminAddress);
        if(AdminPort<1||AdminPort>65535||AdminPort==Port||admin.IsIPv6LinkLocal)throw new ArgumentException("Invalid administration endpoint");
        if(AllowedTargets.Any(x=>!x.StartsWith("iqn.",StringComparison.Ordinal)||x.Length>223))throw new ArgumentException("Invalid target IQN");
    }
    public static void Save(Config c)
    {
        c.Validate();
        Directory.CreateDirectory(DirectoryPath,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        File.SetUnixFileMode(DirectoryPath,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        string tmp=FilePath+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{using(var fs=new FileStream(tmp,new FileStreamOptions{Mode=FileMode.CreateNew,Access=FileAccess.Write,UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite}))
            {JsonSerializer.Serialize(fs,c,ConfigJson.Default.Config);fs.Flush(true);}File.Move(tmp,FilePath,true);}
        finally{if(File.Exists(tmp))File.Delete(tmp);}
    }
}
[JsonSerializable(typeof(Config))]
[JsonSerializable(typeof(MappingInventory))]
[JsonSourceGenerationOptions(WriteIndented=true)]
internal partial class ConfigJson:JsonSerializerContext {}
internal static class Program
{
    static readonly object Gate=new();
    public static void Log(string message)
    {
        lock(Gate)
        {
            try
            {
                Directory.CreateDirectory(Config.DirectoryPath);
                string p=Path.Combine(Config.DirectoryPath,"service.log");
                if(File.Exists(p)&&new FileInfo(p).Length>4*1024*1024)File.Move(p,p+".old",true);
                File.AppendAllText(p,$"{DateTimeOffset.Now:O} {message}\n");
            }
            catch(Exception ex)when(ex is IOException or UnauthorizedAccessException){Console.Error.WriteLine($"{DateTimeOffset.Now:O} {message}");}
        }
    }
    static int Main(string[] args)
    {
        try
        {
            switch(args.FirstOrDefault())
            {
                case "--init":
                    if(!File.Exists(Config.FilePath))Config.Save(new());
                    else
                    {
                        _=Config.Load();
                        File.SetUnixFileMode(Config.DirectoryPath,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
                        File.SetUnixFileMode(Config.FilePath,UnixFileMode.UserRead|UnixFileMode.UserWrite);
                    }
                    return 0;
                case "--admin-token":Console.WriteLine(AdminWeb.Token());return 0;
                case "--admin-bind":
                    if(args.Length!=2)throw new ArgumentException("--admin-bind <local IP>");
                    var admin=Config.Load();admin.AdminAddress=NetworkPolicy.Parse(args[1]).ToString();
                    if(!NetworkPolicy.Interfaces().Any(x=>x.Address.Equals(IPAddress.Parse(admin.AdminAddress))))throw new ArgumentException("Admin address not assigned");
                    Config.Save(admin);Console.WriteLine("Saved; restart QPKG to apply admin endpoint.");return 0;
                case "--list":
                case "--diagnose":
                    foreach(var d in Storage.Scan(Console.WriteLine))Console.WriteLine($"{d.Name} | {d.Path} | {d.Description} | {d.Reason}");
                    return 0;
                case "--self-test":
                    Storage.Test();NetworkPolicy.Test();ChapLogin.Test();
                    IpsecPolicy.TestLayout();
                    TargetServer.TestNetworkListeners().GetAwaiter().GetResult();
                    TargetServer.TestChapSocket().GetAwaiter().GetResult();
                    TargetServer.TestMappingRevocation().GetAwaiter().GetResult();
                    TargetServer.TestDiscovery().GetAwaiter().GetResult();
                    TargetServer.TestExclusiveLogin().GetAwaiter().GetResult();
                    TargetServer.TestIdleTimeout().GetAwaiter().GetResult();
                    TargetServer.TestTapeTransfers().GetAwaiter().GetResult();
                    Console.WriteLine("QNAP backend ABI, VPD and shared protocol tests passed");return 0;
                case null:
                case "--console":
                    using(var stop=new CancellationTokenSource())
                    using(var term=PosixSignalRegistration.Create(PosixSignal.SIGTERM,c=>{c.Cancel=true;stop.Cancel();}))
                    using(var intr=PosixSignalRegistration.Create(PosixSignal.SIGINT,c=>{c.Cancel=true;stop.Cancel();}))
                    {
                        try{new BridgeHost(Config.Load()).Run(stop.Token).GetAwaiter().GetResult();}
                        catch(OperationCanceledException){}
                    }
                    return 0;
                default:Console.Error.WriteLine("Options: --init --list --diagnose --console --self-test --admin-token --admin-bind");return 2;
            }
        }
        catch(Exception ex){Log(ex.ToString());return 1;}
    }
}
