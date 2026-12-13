using Microsoft.Win32;
using System.Text.Json;

namespace IscsiTargets;

internal record MappingRow(string Name,string Kind,string Description,string Path,bool Eligible,bool Enabled,bool Reserved,string Reason);
internal record MappingInventory(DateTimeOffset Updated,MappingRow[] Devices);

internal static class MappingStore
{
    internal const string KeyPath=@"SOFTWARE\IscsiTargets";
    internal const string SelectionValue="EnabledTargets";
    const string InventoryValue="Inventory";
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
        string path=@"Software\IscsiTargets-Test-"+Guid.NewGuid().ToString("N");
        const string a="iqn.2026-12.local.iscsitargets:test-a",b="iqn.2026-12.local.iscsitargets:test-b";
        try
        {
            if(ReadSelection(root,path)!=null||!Selected(a,b,null,[])||Selected(a,b,null,[b]))throw new Exception("Legacy mapping policy");
            WriteSelection(root,path,[a,a]);
            if(ReadSelection(root,path) is not {Length:1} names||!Selected(a,b,names,[a])||Selected(b,a,names,[]))
                throw new Exception("Persistent selection");
            WriteSelection(root,path,[]);
            if(ReadSelection(root,path) is not {Length:0} empty||Selected(a,b,empty,[]))throw new Exception("Empty selection must disable all");
        }
        finally{root.DeleteSubKeyTree(path,false);}
    }
}
