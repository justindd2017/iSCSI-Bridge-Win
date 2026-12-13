using System.Net;
using System.Text.Json;

namespace IscsiBridgeWin;
internal sealed class Config
{
    public string BindAddress {get;set;}="127.0.0.1"; // legacy single-address setting
    public string[]? BindAddresses {get;set;}
    public bool BindAllInterfaces {get;set;}
    public bool AllowAnyClient {get;set;}
    public int Port {get;set;}=3260;
    public SecurityOptions Security {get;set;}=new();
    public bool AllowPublicNetwork {get;set;}=false;
    public string[] AllowedClients {get;set;}=[];
    public int IdleProbeSeconds {get;set;}=30;
    public int ProbeTimeoutSeconds {get;set;}=15;
    public int IoTimeoutSeconds {get;set;}=30;
    public bool TraceScsi {get;set;}=false;
    public string[] DisabledTargets {get;set;}=[];
    public static string DirectoryPath=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),"iSCSI-Bridge-Win");
    public static string FilePath=>Path.Combine(DirectoryPath,"config.json");
    public static Config Load(bool validateNetwork=true)
    {
        var c=File.Exists(FilePath)?JsonSerializer.Deserialize<Config>(File.ReadAllText(FilePath))??throw new IOException("Empty config"):new Config();
        if(c.Port<1||c.Port>65535||
            c.IdleProbeSeconds<1||c.IdleProbeSeconds>3600||c.ProbeTimeoutSeconds<1||c.ProbeTimeoutSeconds>300||
            c.IoTimeoutSeconds<1||c.IoTimeoutSeconds>3600||c.AllowedClients==null||c.DisabledTargets==null)
            throw new IOException("Invalid configuration");
        if(c.Security==null)throw new IOException("Missing security configuration");
        c.Security.OpenFromDisk();
        if(validateNetwork){NetworkPolicy.Validate(c);c.Security.Validate();}
        return c;
    }
    public static void Save(Config c)
    {
        Directory.CreateDirectory(DirectoryPath);
        string tmp=FilePath+".tmp";
        var disk=(Config)c.MemberwiseClone();
        disk.Security=c.Security.ForDisk();
        File.WriteAllText(tmp,JsonSerializer.Serialize(disk,new JsonSerializerOptions{WriteIndented=true}));
        File.Move(tmp,FilePath,true);
        MappingStore.PublishNetwork(c);
    }
}
