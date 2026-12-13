using Microsoft.Win32;
using System.Text.Json;
using System.Security.Cryptography;
using System.Security.Principal;

namespace IscsiBridgeWin;

internal record MappingRow(string Name,string Kind,string Description,string Path,bool Eligible,bool Enabled,bool Reserved,string Reason);
internal record MappingInventory(DateTimeOffset Updated,MappingRow[] Devices);

// Public read-only projection; never serialize the private configuration here.
internal record NetworkView(string BindAddress,string[]? BindAddresses,bool BindAllInterfaces,int Port,
    bool AllowAnyClient,string[] AllowedClients,bool AllowPublicNetwork,string ChapMode="None",bool AuthenticateDiscovery=false,string IpsecMode="Off")
{
    internal static NetworkView From(Config c)=>new(c.BindAddress,c.BindAddresses,c.BindAllInterfaces,c.Port,c.AllowAnyClient,c.AllowedClients,c.AllowPublicNetwork,c.Security.ChapMode,c.Security.AuthenticateDiscovery,c.Security.IpsecMode);
    internal string Token()=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this)));
}
internal static class MappingStore
{
    internal const string KeyPath=@"SOFTWARE\iSCSI-Bridge-Win";
    internal const string SelectionValue="EnabledTargets";
    const string InventoryValue="Inventory";
    const string NetworkValue="NetworkView";
    static RegistryKey Machine()=>RegistryKey.OpenBaseKey(RegistryHive.LocalMachine,RegistryView.Registry64);

    // A missing value is the old automatic-export policy. An explicit empty
    // MULTI_SZ exports nothing; never treat it as automatic mode.
    internal static string[]? ReadSelection(RegistryKey root,string path=KeyPath)
    {
        using var key=root.OpenSubKey(path);
        var value=key?.GetValue(SelectionValue);
        if(value==null)return null;
        if(value is not string[] names||key!.GetValueKind(SelectionValue)!=RegistryValueKind.MultiString)
            throw new IOException("Invalid EnabledTargets registry value (expected REG_MULTI_SZ)");
        return names;
    }
    internal static void WriteSelection(RegistryKey root,string path,IEnumerable<string> names)
    {
        string[] selected=names.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if(selected.Any(n=>!n.StartsWith("iqn.",StringComparison.Ordinal)||n.Length>223||n.Contains('\0')))
            throw new ArgumentException("Invalid target IQN");
        using var key=root.CreateSubKey(path,true)??throw new IOException("Cannot open mapping registry key");
        key.SetValue(SelectionValue,selected,RegistryValueKind.MultiString);
        key.Flush();
    }
    internal static string[]? ReadSelection(){using var root=Machine();return ReadSelection(root);}
    internal static void WriteSelection(IEnumerable<string> names){using var root=Machine();WriteSelection(root,KeyPath,names);}
    internal static string SelectionToken(string[]? names)=>Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(names?.Select(n=>n.ToUpperInvariant()).Distinct().Order(StringComparer.Ordinal).ToArray())));
    internal static void ApplySelection(string expected,IEnumerable<string> names)
    {
        using var identity=WindowsIdentity.GetCurrent();
        if(!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("Administrator approval is required.");
        using var mutex=new Mutex(false,@"Global\IscsiBridgeWinMappingWrite");
        bool locked=false;
        try
        {
            try{locked=mutex.WaitOne(TimeSpan.FromSeconds(5));}catch(AbandonedMutexException){locked=true;}
            if(!locked)throw new IOException("Another mapping update is in progress.");
            if(SelectionToken(ReadSelection())!=expected)throw new IOException("Mappings changed. Refresh before applying.");
            WriteSelection(names);
        }
        finally{if(locked)mutex.ReleaseMutex();}
    }
    internal static void PublishNetwork(Config c)
    {
        using var root=Machine();
        using var key=root.CreateSubKey(KeyPath,true)??throw new IOException("Cannot publish network settings");
        key.SetValue(NetworkValue,JsonSerializer.Serialize(NetworkView.From(c)),RegistryValueKind.String);
    }
    internal static NetworkView? ReadNetwork()
    {
        using var root=Machine();using var key=root.OpenSubKey(KeyPath);
        return key?.GetValue(NetworkValue) is string json?JsonSerializer.Deserialize<NetworkView>(json):null;
    }
    internal static bool Selected(string name,string legacyName,string[]? selected,string[] disabled)
        =>selected!=null?selected.Contains(name,StringComparer.OrdinalIgnoreCase):
            !disabled.Contains(name,StringComparer.OrdinalIgnoreCase)&&!disabled.Contains(legacyName,StringComparer.OrdinalIgnoreCase);
    internal static void Publish(MappingInventory inventory)
    {
        using var root=Machine();
        using var key=root.CreateSubKey(KeyPath,true)??throw new IOException("Cannot publish inventory");
        key.SetValue(InventoryValue,JsonSerializer.Serialize(inventory),RegistryValueKind.String);
    }
    internal static MappingInventory? ReadInventory()
    {
        using var root=Machine();using var key=root.OpenSubKey(KeyPath);
        return key?.GetValue(InventoryValue) is string json?JsonSerializer.Deserialize<MappingInventory>(json):null;
    }
    internal static void Test()
    {
        using var root=RegistryKey.OpenBaseKey(RegistryHive.CurrentUser,RegistryView.Registry64);
        string path=@"Software\IscsiBridgeWin-Test-"+Guid.NewGuid().ToString("N");
        const string a="iqn.2026-12.local.iscsitargets:test-a",b="iqn.2026-12.local.iscsitargets:test-b";
        try
        {
            if(ReadSelection(root,path)!=null||!Selected(a,b,null,[])||Selected(a,b,null,[b]))throw new Exception("Legacy mapping policy");
            if(SelectionToken(null)==SelectionToken([])||SelectionToken([a,b])!=SelectionToken([b,a,a.ToUpperInvariant()]))throw new Exception("Selection revision token");
            WriteSelection(root,path,[a,a]);
            if(ReadSelection(root,path) is not {Length:1} names||!Selected(a,b,names,[a])||Selected(b,a,names,[]))
                throw new Exception("Persistent selection");
            WriteSelection(root,path,[]);
            if(ReadSelection(root,path) is not {Length:0} empty||Selected(a,b,empty,[]))throw new Exception("Empty selection must disable all");
        }
        finally{root.DeleteSubKeyTree(path,false);}
    }
}
