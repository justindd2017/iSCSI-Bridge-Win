using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace IscsiTargets;
internal sealed class Config
{
    public string BindAddress {get;set;}="127.0.0.1";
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
        if(!IPAddress.TryParse(c.BindAddress,out _)||c.Port<1||c.Port>65535||c.AllowedTargets==null||c.DisabledTargets==null||
           c.AllowedClients==null||c.AllowedClients.Any(x=>!IPAddress.TryParse(x,out _))||
           c.IdleProbeSeconds<1||c.IdleProbeSeconds>3600||c.ProbeTimeoutSeconds<1||c.ProbeTimeoutSeconds>300||c.IoTimeoutSeconds<1||c.IoTimeoutSeconds>3600)
            throw new IOException("Invalid configuration");
        return c;
    }
    public static void Save(Config c)
    {
        Directory.CreateDirectory(DirectoryPath);
        string tmp=FilePath+".tmp";
        File.WriteAllText(tmp,JsonSerializer.Serialize(c,ConfigJson.Default.Config));
        File.Move(tmp,FilePath,true);
    }
}
[JsonSerializable(typeof(Config))]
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
                case "--init":if(!File.Exists(Config.FilePath))Config.Save(new());return 0;
                case "--list":
                case "--diagnose":
                    foreach(var d in Storage.Scan(Console.WriteLine))Console.WriteLine($"{d.Name} | {d.Path} | {d.Description} | {d.Reason}");
                    return 0;
                case "--self-test":
                    Storage.Test();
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
                        try{new TargetServer(Config.Load()).Run(stop.Token).GetAwaiter().GetResult();}
                        catch(OperationCanceledException){}
                    }
                    return 0;
                default:Console.Error.WriteLine("Options: --init --list --diagnose --console --self-test");return 2;
            }
        }
        catch(Exception ex){Log(ex.ToString());return 1;}
    }
}
