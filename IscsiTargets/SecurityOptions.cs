using System.Text;
using System.Text.Json;
using System.Security.Cryptography;

namespace IscsiTargets;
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
    internal string Revision()=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this)));
}
internal record SecurityUpdate(string Revision,SecurityOptions Options);
