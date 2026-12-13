using System.Security.Cryptography;
using System.Text;

namespace IscsiBridgeWin;
// Per-connection RFC 7143 security-stage state. No physical device is claimed until
// authentication completes. CHAP algorithm 5 is MD5, as used by Windows iSCSI.
internal sealed class ChapLogin(SecurityOptions options,bool discovery)
{
    readonly bool required=options.ChapMode!="None"&&(!discovery||options.AuthenticateDiscovery);
    int stage;
    byte id;
    byte[] challenge=[];
    internal bool Complete=>!required||stage==3;
    internal bool Process(int csg,Dictionary<string,string> keys,List<string> reply,ref bool transit)
    {
        if(!required)
        {
            if(keys.Keys.Any(k=>k.StartsWith("CHAP_",StringComparison.Ordinal)))return false;
            if(keys.TryGetValue("AuthMethod",out var offer))
            {
                if(!offer.Split(',').Contains("None"))return false;
                reply.Add("AuthMethod=None");
            }
            return true;
        }
        if(stage==3)return !keys.ContainsKey("AuthMethod")&&!keys.Keys.Any(k=>k.StartsWith("CHAP_",StringComparison.Ordinal));
        if(csg!=0)return false;
        if(stage==0)
        {
            if(!keys.TryGetValue("AuthMethod",out var offer)||!offer.Split(',').Contains("CHAP"))return false;
            reply.Add("AuthMethod=CHAP");stage=1;
            // Some initiators offer the algorithm together with AuthMethod.
            if(!keys.ContainsKey("CHAP_A")){transit=false;return true;}
        }
        else if(keys.ContainsKey("AuthMethod"))return false;
        if(stage==1)
        {
            if(!keys.TryGetValue("CHAP_A",out var alg)||!alg.Split(',').Contains("5")||
               keys.ContainsKey("CHAP_N")||keys.ContainsKey("CHAP_R")||keys.ContainsKey("CHAP_I")||keys.ContainsKey("CHAP_C"))return false;
            id=(byte)RandomNumberGenerator.GetInt32(256);
            challenge=RandomNumberGenerator.GetBytes(32);
            reply.Add("CHAP_A=5");reply.Add("CHAP_I="+id);reply.Add("CHAP_C=0x"+Convert.ToHexString(challenge));
            stage=2;transit=false;return true;
        }
        if(keys.ContainsKey("CHAP_A")||!keys.TryGetValue("CHAP_N",out var name)||name!=options.ChapName||
           !keys.TryGetValue("CHAP_R",out var encoded)||!Decode(encoded,out var actual)||actual.Length!=16||
           !CryptographicOperations.FixedTimeEquals(actual,Digest(id,options.ChapSecret,challenge)))return false;
        bool reverse=keys.ContainsKey("CHAP_I")||keys.ContainsKey("CHAP_C");
        if(options.ChapMode=="Mutual")
        {
            if(!reverse||!keys.TryGetValue("CHAP_I",out var remoteId)||!byte.TryParse(remoteId,out byte remote)||
                !keys.TryGetValue("CHAP_C",out var remoteChallenge)||!Decode(remoteChallenge,out var bytes)||
                bytes.Length<16||bytes.Length>1024||bytes.AsSpan().SequenceEqual(challenge))return false;
            reply.Add("CHAP_N="+options.MutualName);
            reply.Add("CHAP_R=0x"+Convert.ToHexString(Digest(remote,options.MutualSecret,bytes)));
        }
        else if(reverse)return false;
        stage=3;return true;
    }
    internal static byte[] Digest(byte id,string secret,byte[] challenge)
    {
        byte[] key=Encoding.ASCII.GetBytes(secret);
        byte[] buffer=new byte[1+key.Length+challenge.Length];
        buffer[0]=id;key.CopyTo(buffer,1);challenge.CopyTo(buffer,1+key.Length);
        try{return MD5.HashData(buffer);}
        finally{CryptographicOperations.ZeroMemory(key);CryptographicOperations.ZeroMemory(buffer);}
    }
    internal static bool Decode(string encoded,out byte[] data)
    {
        data=[];
        if(encoded.Length>4098)return false;
        try
        {
            if(encoded.StartsWith("0x",StringComparison.OrdinalIgnoreCase))data=Convert.FromHexString(encoded[2..]);
            else if(encoded.StartsWith("0b",StringComparison.OrdinalIgnoreCase))data=Convert.FromBase64String(encoded[2..]);
            else return false;
            return data.Length>0;
        }
        catch(FormatException){return false;}
    }
    internal static void Test()
    {
        if(Convert.ToHexString(Digest(42,"0123456789ab",Enumerable.Range(0,32).Select(i=>(byte)i).ToArray()))!="703259A82FB358EEB6E5C1DADFDCD960")throw new Exception("CHAP MD5 known vector");
        var options=new SecurityOptions{ChapMode="Mutual",ChapName="initiator",ChapSecret="0123456789ab",MutualName="target",MutualSecret="abcdefghijkl"};
        options.Validate();
        var s=new ChapLogin(options,false);bool t=true;List<string> r=[];
        if(s.Complete||!s.Process(0,new(){["AuthMethod"]="None,CHAP"},r,ref t)||t||!r.Contains("AuthMethod=CHAP"))
            throw new Exception("CHAP selection");
        r.Clear();t=true;
        if(!s.Process(0,new(){["CHAP_A"]="5"},r,ref t)||t||s.Complete)throw new Exception("CHAP challenge");
        var values=r.Select(x=>x.Split('=',2)).ToDictionary(x=>x[0],x=>x[1]);
        byte id=byte.Parse(values["CHAP_I"]);
        if(!Decode(values["CHAP_C"],out var challenge))throw new Exception("CHAP challenge format");
        var reverse=RandomNumberGenerator.GetBytes(32);
        r.Clear();t=true;
        if(!s.Process(0,new(){["CHAP_N"]="initiator",["CHAP_R"]="0x"+Convert.ToHexString(Digest(id,options.ChapSecret,challenge)),
            ["CHAP_I"]="42",["CHAP_C"]="0b"+Convert.ToBase64String(reverse)},r,ref t)||!s.Complete||
            !r.Contains("CHAP_N=target")||!r.Contains("CHAP_R=0x"+Convert.ToHexString(Digest(42,options.MutualSecret,reverse))))
            throw new Exception("Mutual CHAP");
        var failed=new ChapLogin(options,false);t=true;r.Clear();
        if(failed.Process(1,new(),r,ref t)||failed.Process(0,new(){["AuthMethod"]="None"},r,ref t))throw new Exception("CHAP bypass");
        var discovery=new ChapLogin(options,true);
        if(!discovery.Complete)throw new Exception("Optional discovery CHAP");
        options.AuthenticateDiscovery=true;if(new ChapLogin(options,true).Complete)throw new Exception("Required discovery CHAP");
    }
}
