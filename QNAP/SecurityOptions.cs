using System.Text;
namespace IscsiTargets;
internal sealed class SecurityOptions
{
    public string ChapMode {get;set;}="None";
    public bool AuthenticateDiscovery {get;set;}
    public string ChapName {get;set;}="";
    public string ChapSecret {get;set;}="";
    public string MutualName {get;set;}="";
    public string MutualSecret {get;set;}="";
    internal void Validate()
    {
        if(ChapMode is not ("None" or "OneWay" or "Mutual"))throw new ArgumentException("Invalid CHAP mode");
        if(ChapMode=="None"){if(AuthenticateDiscovery)throw new ArgumentException("Discovery CHAP requires CHAP");return;}
        Name(ChapName);Secret(ChapSecret);
        if(ChapMode=="Mutual"){Name(MutualName);Secret(MutualSecret);if(ChapSecret==MutualSecret)throw new ArgumentException("CHAP secrets must differ");}
    }
    static void Name(string s){if(string.IsNullOrEmpty(s)||s.Length>223||s.Any(c=>c<33||c>126))throw new ArgumentException("Invalid CHAP username");}
    static void Secret(string s){if(s==null||s.Length<12||s.Length>15||s.Any(c=>c<32||c>126))throw new ArgumentException("Use 12–15 printable ASCII CHAP secret characters");}
}
internal record MappingRow(string Name,string Kind,string Description,string Path,bool Eligible,bool Enabled,bool Reserved,string Reason);
internal record MappingInventory(DateTimeOffset Updated,MappingRow[] Devices);
internal static class InventorySnapshot
{
    internal static MappingInventory? Current;
    internal static void Publish(MappingInventory inv)=>Volatile.Write(ref Current,inv);
}
