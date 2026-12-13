using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
namespace IscsiTargets;
internal sealed class AdminWeb(BridgeHost host,Config initial)
{
    const UnixFileMode Private=UnixFileMode.UserRead|UnixFileMode.UserWrite;
    static readonly object CredentialGate=new();
    readonly string csrf=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    static string CredentialPath=>Path.Combine(Config.DirectoryPath,"admin.token");
    static void PrivateWrite(string path,byte[] bytes)
    {
        using var fs=new FileStream(path,new FileStreamOptions{Mode=FileMode.CreateNew,Access=FileAccess.Write,UnixCreateMode=Private});
        fs.Write(bytes);fs.Flush(true);
    }
    internal static string Token()
    {
        lock(CredentialGate)
        {
            Directory.CreateDirectory(Config.DirectoryPath,Private|UnixFileMode.UserExecute);
            File.SetUnixFileMode(Config.DirectoryPath,Private|UnixFileMode.UserExecute);
            if(!File.Exists(CredentialPath))
            {
                string temp=CredentialPath+"."+Guid.NewGuid().ToString("N");
                try
                {
                    PrivateWrite(temp,Encoding.ASCII.GetBytes(Convert.ToHexString(RandomNumberGenerator.GetBytes(24))));
                    try{File.Move(temp,CredentialPath,false);}
                    catch(IOException)when(File.Exists(CredentialPath)){}
                }
                finally{if(File.Exists(temp))File.Delete(temp);}
            }
            File.SetUnixFileMode(CredentialPath,Private);
            return File.ReadAllText(CredentialPath).Trim();
        }
    }
    static X509Certificate2 Certificate()
    {
        string path=Path.Combine(Config.DirectoryPath,"admin.pfx");
        if(!File.Exists(path))
        {
            using var rsa=RSA.Create(3072);
            var req=new CertificateRequest("CN=iSCSI-Bridge-QNAP",rsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false,false,0,true));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature|X509KeyUsageFlags.KeyEncipherment,true));
            var san=new SubjectAlternativeNameBuilder();san.AddDnsName("localhost");san.AddIpAddress(IPAddress.Loopback);
            san.AddIpAddress(IPAddress.IPv6Loopback);
            foreach(var i in NetworkPolicy.Interfaces().Where(i=>!i.Address.IsIPv6LinkLocal))san.AddIpAddress(i.Address);
            req.CertificateExtensions.Add(san.Build());
            using var cert=req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),DateTimeOffset.UtcNow.AddYears(5));
            PrivateWrite(path,cert.Export(X509ContentType.Pfx));
        }
        File.SetUnixFileMode(path,Private);
        return X509CertificateLoader.LoadPkcs12FromFile(path,null,X509KeyStorageFlags.EphemeralKeySet);
    }
    internal async Task Run(CancellationToken token)
    {
        string password=Token();
        using var cert=Certificate();
        var listener=new TcpListener(NetworkPolicy.Parse(initial.AdminAddress),initial.AdminPort);
        listener.Start(16);
        Program.Log($"HTTPS administration endpoint {listener.LocalEndpoint}; certificate SHA256={cert.GetCertHashString(HashAlgorithmName.SHA256)}");
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(token);
        using var slots=new SemaphoreSlim(8);
        List<Task> tasks=[];
        try
        {
            while(!lifetime.IsCancellationRequested)
            {
                var client=await listener.AcceptTcpClientAsync(lifetime.Token);
                if(!slots.Wait(0)){client.Dispose();continue;}
                tasks.RemoveAll(t=>t.IsCompleted);
                tasks.Add(Task.Run(async()=>{
                    using(client)
                    try{await Handle(client,cert,password,lifetime.Token);}
                    catch(Exception){/* Do not log request headers, credentials or form bodies. */}
                    finally{slots.Release();}
                }));
            }
        }
        catch(OperationCanceledException)when(token.IsCancellationRequested){}
        finally{lifetime.Cancel();listener.Stop();await Task.WhenAll(tasks);}
    }
    static async Task<string> Header(Stream stream,CancellationToken ct)
    {
        using var m=new MemoryStream();byte[] b=new byte[1];
        int tail=0;
        while(m.Length<16384)
        {
            if(await stream.ReadAsync(b,ct)==0)throw new IOException("Incomplete HTTP header");
            m.WriteByte(b[0]);tail=(tail<<8)|b[0];
            if(tail==0x0d0a0d0a)return Encoding.ASCII.GetString(m.ToArray());
        }
        throw new IOException("HTTP header too long");
    }
    static async Task Reply(Stream stream,int code,string body,CancellationToken ct,string extra="")
    {
        byte[] data=Encoding.UTF8.GetBytes(body);
        string reason=code switch{200=>"OK",303=>"See Other",401=>"Unauthorized",403=>"Forbidden",400=>"Bad Request",_=>"Method Not Allowed"};
        string h=$"HTTP/1.1 {code} {reason}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {data.Length}\r\nConnection: close\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nX-Frame-Options: DENY\r\nReferrer-Policy: no-referrer\r\nContent-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'\r\n{extra}\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(h),ct);await stream.WriteAsync(data,ct);
    }
    static bool EqualsSecret(string a,string b)=>CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a),Encoding.UTF8.GetBytes(b));
    static bool Auth(Dictionary<string,string> headers,string password)
    {
        if(!headers.TryGetValue("Authorization",out var value)||!value.StartsWith("Basic ",StringComparison.OrdinalIgnoreCase))return false;
        try{return EqualsSecret(Encoding.UTF8.GetString(Convert.FromBase64String(value[6..])),"admin:"+password);}
        catch(FormatException){return false;}
    }
    async Task Handle(TcpClient client,X509Certificate2 cert,string password,CancellationToken token)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var tls=new SslStream(client.GetStream(),false);
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions{ServerCertificate=cert,EnabledSslProtocols=SslProtocols.Tls12|SslProtocols.Tls13},timeout.Token);
        var lines=(await Header(tls,timeout.Token)).Split("\r\n");
        var req=lines[0].Split(' ');
        if(req.Length!=3||req[1]!="/"||!req[2].StartsWith("HTTP/1.")){await Reply(tls,400,"Invalid request",timeout.Token);return;}
        var headers=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach(var line in lines.Skip(1).Where(l=>l.Length>0))
        {
            int colon=line.IndexOf(':');if(colon<=0||!headers.TryAdd(line[..colon],line[(colon+1)..].Trim()))throw new IOException("Invalid HTTP header");
        }
        if(!Auth(headers,password)){await Reply(tls,401,"Administration login required",timeout.Token,"WWW-Authenticate: Basic realm=\"iSCSI-Bridge-QNAP\", charset=\"UTF-8\"\r\n");return;}
        if(req[0]=="GET"){await Reply(tls,200,Page(),timeout.Token);return;}
        if(req[0]!="POST"){await Reply(tls,405,"Use GET or POST",timeout.Token);return;}
        if(headers.ContainsKey("Transfer-Encoding")||!headers.TryGetValue("Content-Length",out var len)||!int.TryParse(len,out int count)||count<0||count>65536||
            !headers.TryGetValue("Content-Type",out var type)||!type.StartsWith("application/x-www-form-urlencoded",StringComparison.OrdinalIgnoreCase))
        {await Reply(tls,400,"Invalid form",timeout.Token);return;}
        byte[] body=new byte[count];await tls.ReadExactlyAsync(body,timeout.Token);
        var form=Encoding.UTF8.GetString(body).Split('&',StringSplitOptions.RemoveEmptyEntries).Select(s=>s.Split('=',2))
            .Where(a=>a.Length==2).GroupBy(a=>WebUtility.UrlDecode(a[0])).ToDictionary(g=>g.Key,g=>g.Select(a=>WebUtility.UrlDecode(a[1])).ToArray());
        string Value(string k)=>form.GetValueOrDefault(k)?.FirstOrDefault()??"";
        bool Checked(string k)=>form.ContainsKey(k);
        if(!EqualsSecret(Value("csrf"),csrf)){await Reply(tls,403,"Invalid form token; reload",timeout.Token);return;}
        // Long physical I/O drain is allowed; client disconnect does not cancel an accepted configuration operation.
        timeout.CancelAfter(Timeout.Infinite);
        try
        {
            var c=Config.Load();
            if(Value("action")=="mapping")
            {
                if(!Checked("confirmMapping"))throw new ArgumentException("Confirm that removed mappings are safe to disconnect.");
                var selected=form.GetValueOrDefault("target")??[];
                var valid=Storage.Scan().Where(d=>d.Eligible).Select(d=>d.Name).Concat(c.AllowedTargets).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if(selected.Any(x=>!valid.Contains(x)))throw new ArgumentException("Unknown or ineligible target.");
                c.AllowedTargets=selected.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();c.DisabledTargets=[];
                await host.Apply(c,Value("revision"),true);
            }
            else if(Value("action")=="network")
            {
                if(!Checked("confirm"))throw new ArgumentException("Confirm that clients are disconnected.");
                c.BindAllInterfaces=Checked("all");c.BindAddresses=form.GetValueOrDefault("bind")??[];
                c.BindAddress=c.BindAddresses.FirstOrDefault()??"127.0.0.1";
                c.Port=int.Parse(Value("port"));c.AllowAnyClient=Checked("any");
                c.AllowedClients=c.AllowAnyClient?[]:Value("clients").Split(new[]{' ','\r','\n','\t',',',';'},StringSplitOptions.RemoveEmptyEntries).Select(s=>NetworkPolicy.ParseClient(s).Canonical).Distinct().ToArray();
                c.RequireIpsec=Checked("ipsec");
                var s=c.Security;s.ChapMode=Value("chap");s.AuthenticateDiscovery=s.ChapMode!="None"&&Checked("discovery");
                s.ChapName=Value("name");s.MutualName=Value("reverseName");
                if(Value("secret").Length!=0)s.ChapSecret=Value("secret");
                if(Value("reverseSecret").Length!=0)s.MutualSecret=Value("reverseSecret");
                if(s.ChapMode=="None"){s.ChapSecret="";s.ChapName="";}
                if(s.ChapMode!="Mutual"){s.MutualSecret="";s.MutualName="";}
                await host.Apply(c,Value("revision"),false);
            }
            else throw new ArgumentException("Unknown configuration operation.");
            await Reply(tls,303,"Saved",token,"Location: /\r\n");
        }
        catch(Exception ex){await Reply(tls,400,Page(ex.Message),token);}
    }
    static string H(string? s)=>WebUtility.HtmlEncode(s??"");
    static string C(bool check)=>check?" checked":"";
    string Page(string? error=null)
    {
        var c=Config.Load();var inv=Volatile.Read(ref InventorySnapshot.Current);
        var rows=(inv!=null&&DateTimeOffset.UtcNow-inv.Updated<TimeSpan.FromSeconds(15)?inv.Devices:[]).ToList();
        foreach(var d in Storage.Scan().Where(d=>!rows.Any(r=>r.Name==d.Name)))rows.Add(new(d.Name,d.Kind,d.Description,d.Path,d.Eligible,false,false,d.Reason));
        foreach(var name in c.AllowedTargets.Where(n=>!rows.Any(r=>r.Name==n)))rows.Add(new(name,"Tape",name,"",false,true,false,"Not detected"));
        string rev=BridgeHost.Revision(c);
        var b=new StringBuilder();
        b.Append("""<!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>iSCSI-Bridge-QNAP</title><style>body{font:15px system-ui,sans-serif;background:#f4f6f8;color:#172332;max-width:1100px;margin:24px auto;padding:0 18px}section{background:white;border:1px solid #d6dce3;padding:18px;margin:16px 0;border-radius:8px}h1,h2{margin-top:0}label{display:block;margin:9px 0}input,select,textarea,button{font:inherit}input[type=text],input[type=password],textarea{width:min(95%,680px);padding:7px}table{width:100%;border-collapse:collapse}td,th{text-align:left;padding:8px;border-bottom:1px solid #ddd;overflow-wrap:anywhere}button{background:#175a92;color:white;border:0;border-radius:5px;padding:10px 16px;cursor:pointer}.warn{color:#943b0c}small{color:#526174}</style><h1>iSCSI-Bridge-QNAP</h1>""");
        b.Append("<p>"+H(host.Status)+" · <a href='/'>Refresh</a></p>");
        if(error!=null)b.Append("<p class='warn'>"+H(error)+"</p>");
        void Form(string action){b.Append($"<form method='post' action='/'><input type='hidden' name='csrf' value='{csrf}'><input type='hidden' name='revision' value='{rev}'><input type='hidden' name='action' value='{action}'>");}
        b.Append("<section><h2>Physical tape mappings</h2><p>Only selected eligible tapes are exported. Removing a connected mapping disconnects it after physical I/O drains. Unmount and disconnect first.</p>");
        Form("mapping");b.Append("<table><tr><th>Export</th><th>Device</th><th>Reservation</th><th>Target IQN</th></tr>");
        foreach(var d in rows)
        {
            bool enabled=c.AllowedTargets.Contains(d.Name,StringComparer.OrdinalIgnoreCase);
            b.Append($"<tr><td><input type='checkbox' name='target' value='{H(d.Name)}'{C(enabled)}{(!d.Eligible&&!enabled?" disabled":"")}></td><td>{H(d.Description)}<br><small>{H(d.Path)}</small></td><td>{H(d.Reserved?"Reserved":d.Eligible?(enabled?"Mapped / free":"Local / free"):d.Reason)}</td><td>{H(d.Name)}</td></tr>");
        }
        b.Append("</table><label><input type='checkbox' name='confirmMapping' required> I have safely disconnected any devices being removed.</label><p><button>Apply device mappings</button></p></form></section><section><h2>Network and security</h2>");
        Form("network");
        b.Append($"<label><input type='checkbox' name='all'{C(c.BindAllInterfaces)}> All interfaces (IPv4 and IPv6)</label>");
        var selected=(c.BindAddresses??[c.BindAddress]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach(var i in NetworkPolicy.Interfaces())
        {var ip=i.Address.ToString();b.Append($"<label><input type='checkbox' name='bind' value='{H(ip)}'{C(selected.Remove(ip))}> {H(i.Label)}</label>");}
        foreach(var ip in selected)b.Append($"<label><input type='checkbox' name='bind' value='{H(ip)}' checked> {H(ip)} (unavailable)</label>");
        b.Append($"<label>TCP port <input type='number' name='port' min='1' max='65535' value='{c.Port}' required></label><label><input type='checkbox' name='any'{C(c.AllowAnyClient)}> Allow any initiator IP</label><label>Authorized IPv4/IPv6 addresses and CIDR/netmasks<br><textarea name='clients' rows='4'>{H(string.Join('\n',c.AllowedClients))}</textarea></label>");
        b.Append("<h3>CHAP authentication</h3><label>Mode <select name='chap'>");
        foreach(var mode in new[]{"None","OneWay","Mutual"})b.Append($"<option{(c.Security.ChapMode==mode?" selected":"")}>{mode}</option>");
        b.Append($"</select></label><label><input type='checkbox' name='discovery'{C(c.Security.AuthenticateDiscovery)}> Require discovery CHAP</label><label>Initiator name<br><input type='text' name='name' value='{H(c.Security.ChapName)}'></label><label>Initiator secret (blank retains current)<br><input type='password' name='secret' autocomplete='new-password'></label><label>Reverse name<br><input type='text' name='reverseName' value='{H(c.Security.MutualName)}'></label><label>Reverse secret (blank retains current)<br><input type='password' name='reverseSecret' autocomplete='new-password'></label>");
        b.Append($"<h3>IPsec</h3><label><input type='checkbox' name='ipsec'{C(c.RequireIpsec)}> Require kernel transport ESP (external IKE configuration)</label><p class='warn'>Configure matching encrypted ESP SAs using the NAS IPsec administrator first. No automatic VPN/QuFirewall changes. No plaintext fallback when socket policy installation fails.</p><label><input type='checkbox' name='confirm' required> I have unmounted filesystems and disconnected initiators; applying network/security settings restarts the target listener.</label><button>Apply network and security</button></form></section>");
        b.Append("<p><small>Administration uses HTTPS and a separate local administrator token. This is not the QTS login. Configure the NAS firewall for the storage and admin networks.</small></p></html>");
        return b.ToString();
    }
}
