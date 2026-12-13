using System.Text;
using System.Text.Json;
using System.Security.Cryptography;

namespace IscsiBridgeWin;
internal sealed class SecurityOptions
{
    public string ChapMode {get;set;}="None"; // None, OneWay, Mutual
    public bool AuthenticateDiscovery {get;set;}
    public string ChapName {get;set;}="";
    public string ChapSecret {get;set;}="";
    public string MutualName {get;set;}="";
    public string MutualSecret {get;set;}="";
    public string IpsecMode {get;set;}="Off"; // Off, Psk, SystemPolicy
    public string IpsecKey {get;set;}="";
    internal void Validate()
    {
        if(ChapMode is not ("None" or "OneWay" or "Mutual")||IpsecMode is not ("Off" or "Psk" or "SystemPolicy"))
            throw new ArgumentException("Invalid authentication or encryption mode.");
        if(ChapMode!="None")
        {
            Name(ChapName);Secret(ChapSecret);
            if(ChapMode=="Mutual")
            {
                Name(MutualName);Secret(MutualSecret);
                if(ChapSecret==MutualSecret)throw new ArgumentException("Forward and reverse CHAP secrets must differ.");
            }
        }
        else if(AuthenticateDiscovery)throw new ArgumentException("Discovery CHAP requires CHAP to be enabled.");
        if(IpsecMode=="Psk"&&(IpsecKey==null||IpsecKey.Length<16||IpsecKey.Length>128||IpsecKey.Any(c=>c<32||c>126)))
            throw new ArgumentException("IPsec PSK must be 16–128 printable ASCII characters.");
    }
    static void Name(string value)
    {
        if(string.IsNullOrEmpty(value)||value.Length>223||value.Any(c=>c<33||c>126))
            throw new ArgumentException("CHAP name must contain 1–223 printable non-space ASCII characters.");
    }
    static void Secret(string value)
    {
        // Windows mutual CHAP API requires at least 12 bytes and less than 16.
        if(value==null||value.Length<12||value.Length>15||value.Any(c=>c<32||c>126))
            throw new ArgumentException("Use a 12–15 character printable ASCII CHAP secret for Windows compatibility.");
    }
    const string ProtectedPrefix="dpapi-v1:";
    static string Protect(string value)
    {
        if(string.IsNullOrEmpty(value))return "";
        byte[] data=Encoding.UTF8.GetBytes(value);
        try{return ProtectedPrefix+Convert.ToBase64String(ProtectedData.Protect(data,null,DataProtectionScope.LocalMachine));}
        finally{CryptographicOperations.ZeroMemory(data);}
    }
    static string Unprotect(string value)
    {
        if(!value.StartsWith(ProtectedPrefix,StringComparison.Ordinal))return value;
        byte[] data=ProtectedData.Unprotect(Convert.FromBase64String(value[ProtectedPrefix.Length..]),null,DataProtectionScope.LocalMachine);
        try{return Encoding.UTF8.GetString(data);}
        finally{CryptographicOperations.ZeroMemory(data);}
    }
    internal SecurityOptions ForDisk()
    {
        var copy=(SecurityOptions)MemberwiseClone();
        copy.ChapSecret=Protect(ChapSecret);copy.MutualSecret=Protect(MutualSecret);copy.IpsecKey=Protect(IpsecKey);
        return copy;
    }
    internal void OpenFromDisk()
    {
        ChapSecret=Unprotect(ChapSecret);MutualSecret=Unprotect(MutualSecret);IpsecKey=Unprotect(IpsecKey);
    }
    internal static void TestProtection()
    {
        var original=new SecurityOptions{ChapSecret="test-secret-123",MutualSecret="test-reverse-12",IpsecKey="test-psk-abcdefgh"};
        var disk=original.ForDisk();
        string text=JsonSerializer.Serialize(disk);
        if(text.Contains(original.ChapSecret)||text.Contains(original.MutualSecret)||text.Contains(original.IpsecKey))
            throw new Exception("Plaintext service credential serialization");
        disk.OpenFromDisk();
        if(disk.Revision()!=original.Revision())throw new Exception("Credential protection roundtrip");
        string view=JsonSerializer.Serialize(NetworkView.From(new Config{Security=original}));
        if(view.Contains(original.ChapSecret)||view.Contains(original.MutualSecret)||view.Contains(original.IpsecKey)||view.Contains("ChapSecret"))
            throw new Exception("Public registry view leaks a secret");
    }
    internal string Revision()=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this)));
}
internal record SecurityUpdate(string Revision,SecurityOptions Options);
