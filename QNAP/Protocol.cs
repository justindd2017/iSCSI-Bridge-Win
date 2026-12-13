using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace IscsiTargets;

internal sealed class Pdu
{
    public byte[] H = new byte[48];
    public byte[] Data = [];
    public byte Op => (byte)(H[0]&0x3f);
    public uint Get(int i)=>BinaryPrimitives.ReadUInt32BigEndian(H.AsSpan(i,4));
    public void Set(int i,uint v)=>BinaryPrimitives.WriteUInt32BigEndian(H.AsSpan(i,4),v);
    public static async Task<Pdu> Read(Stream s,CancellationToken ct)
    {
        Pdu p=new();
        await s.ReadExactlyAsync(p.H,ct);
        if(p.H[4]!=0) throw new IOException("AHS unsupported");
        int n=(p.H[5]<<16)|(p.H[6]<<8)|p.H[7];
        if(n>1024*1024) throw new IOException("PDU too large");
        byte[] b=new byte[(n+3)&~3];
        await s.ReadExactlyAsync(b,ct);
        p.Data=b[..n];
        return p;
    }
    public async Task Send(Stream s,CancellationToken ct)
    {
        int n=Data.Length;
        H[5]=(byte)(n>>16);H[6]=(byte)(n>>8);H[7]=(byte)n;
        await s.WriteAsync(H,ct);
        await s.WriteAsync(Data,ct);
        if((n&3)!=0) await s.WriteAsync(new byte[4-(n&3)],ct);
    }
    public Dictionary<string,string> Keys()=>Encoding.UTF8.GetString(Data).Split('\0',StringSplitOptions.RemoveEmptyEntries)
        .Where(x=>x.Contains('=')).GroupBy(x=>x[..x.IndexOf('=')]).ToDictionary(g=>g.Key,g=>g.Last()[(g.Last().IndexOf('=')+1)..]);
    public void Text(IEnumerable<string> pairs)=>Data=Encoding.UTF8.GetBytes(string.Join('\0',pairs)+"\0");
}

internal sealed class TargetServer(Config config, Func<List<Device>>? testDevices=null, Func<byte[],bool,bool,byte[],int,ScsiResult>? testExecute=null, Func<Device,SafeFileHandle>? testOpen=null, Func<Device,bool>? testAllowed=null)
{
    const int MaxTransfer=16*1024*1024, Segment=1024*1024, BurstLimit=4*1024*1024;
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string,Device> Claims=new(StringComparer.OrdinalIgnoreCase);
    readonly SemaphoreSlim slots=new(16);
    int nextSession=0;
    public async Task Run(CancellationToken ct)
    {
        var listeners=new List<TcpListener>();
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sessions=new List<Task>();
        object gate=new();
        Task inventory=Task.CompletedTask;
        async Task Accept(TcpListener listener)
        {
            try
            {
                while(!lifetime.IsCancellationRequested)
                {
                    var client=await listener.AcceptTcpClientAsync(lifetime.Token);
                    if(config.RequireIpsec){try{IpsecPolicy.Require(client.Client);}catch(Exception ex){Program.Log("IPsec socket policy failed: "+ex.Message);client.Dispose();throw;}}
                    var remote=((IPEndPoint)client.Client.RemoteEndPoint!).Address;
                    if(!NetworkPolicy.ClientAllowed(config,remote)||!slots.Wait(0))
                    {Program.Log($"Connection refused from {remote}: client not allowed or session limit reached");client.Dispose();continue;}
                    lock(gate)
                    {
                        sessions.RemoveAll(t=>t.IsCompleted);
                        sessions.Add(Task.Run(async()=>
                        {
                            using(client)
                            try{await Session(client,lifetime.Token);}
                            catch(Exception ex){Program.Log("Session: "+ex.Message);}
                            finally{slots.Release();}
                        }));
                    }
                }
            }
            catch(OperationCanceledException)when(lifetime.IsCancellationRequested){}
            catch{lifetime.Cancel();throw;}
        }
        try
        {
            foreach(var address in NetworkPolicy.ListenAddresses(config))
            {
                var listener=new TcpListener(address,config.Port);
                listeners.Add(listener);
                listener.Server.ExclusiveAddressUse=true;
                if(config.RequireIpsec)IpsecPolicy.Require(listener.Server);
                if(address.AddressFamily==AddressFamily.InterNetworkV6)listener.Server.DualMode=false;
                listener.Start();
                Program.Log($"Listening on {listener.LocalEndpoint}");
            }
            inventory=testDevices==null?Task.Run(()=>InventoryLoop(lifetime.Token)):Task.CompletedTask;
            await Task.WhenAll(listeners.Select(Accept));
        }
        finally
        {
            lifetime.Cancel();
            foreach(var listener in listeners)listener.Stop();
            Task[] active;lock(gate)active=sessions.ToArray();
            await Task.WhenAll(active);
            await inventory;
        }
    }
    bool Allowed(Device d,Config selection)
    {
        if(testAllowed!=null)return testAllowed(d);
        return (testDevices!=null||selection.AllowedTargets.Contains(d.Name,StringComparer.OrdinalIgnoreCase))
            &&!selection.DisabledTargets.Contains(d.Name,StringComparer.OrdinalIgnoreCase)
            &&!selection.DisabledTargets.Contains(Storage.LegacyName(d.Path),StringComparer.OrdinalIgnoreCase);
    }
    bool AllowedNow(Device d)
    {
        try{return Allowed(d,testDevices==null?Config.Load():config);}
        catch(Exception ex){Program.Log("Mapping config read failed; denying export: "+ex.Message);return false;}
    }
    List<Device> Inventory()
    {
        Device[] reserved=Claims.Values.ToArray();
        // Preserve the known identity of a claimed device, even when metadata opens are refused.
        return reserved.Concat(testDevices?.Invoke()??Storage.Scan()).DistinctBy(d=>d.Name,StringComparer.OrdinalIgnoreCase).ToList();
    }
    List<Device> Available()
    {
        try
        {
            var selection=testDevices==null?Config.Load():config;
            return Inventory().Where(d=>d.Eligible&&Allowed(d,selection)).ToList();
        }
        catch(Exception ex){Program.Log("Mapping discovery failed: "+ex.Message);return [];}
    }
    async Task InventoryLoop(CancellationToken ct)
    {
        while(!ct.IsCancellationRequested)
        {
            try
            {
                var selection=Config.Load();
                var devices=Inventory().Select(d=>new MappingRow(d.Name,d.Kind,d.Description,d.Path,d.Eligible,
                    Allowed(d,selection),Claims.ContainsKey(d.Name),d.Reason)).ToArray();
                InventorySnapshot.Publish(new(DateTimeOffset.UtcNow,devices));
            }
            catch(Exception ex){Program.Log("Inventory update failed: "+ex.Message);}
            try{await Task.Delay(TimeSpan.FromSeconds(3),ct);}catch(OperationCanceledException){break;}
        }
    }
    async Task Session(TcpClient client,CancellationToken serviceToken)
    {
        string remote=client.Client.RemoteEndPoint?.ToString()??"unknown";
        Program.Log($"Connection accepted from {remote}");
        client.NoDelay=true;
        // Transport-level fallback also detects dead peers during synchronous physical I/O.
        client.Client.SetSocketOption(SocketOptionLevel.Socket,SocketOptionName.KeepAlive,true);
        client.Client.SetSocketOption(SocketOptionLevel.Tcp,SocketOptionName.TcpKeepAliveTime,config.IdleProbeSeconds);
        client.Client.SetSocketOption(SocketOptionLevel.Tcp,SocketOptionName.TcpKeepAliveInterval,5);
        client.Client.SetSocketOption(SocketOptionLevel.Tcp,SocketOptionName.TcpKeepAliveRetryCount,3);
        using var sessionStop=CancellationTokenSource.CreateLinkedTokenSource(serviceToken);
        using var registration=sessionStop.Token.Register(()=>client.Dispose());
        var s=client.GetStream();
        CancellationToken ct=sessionStop.Token;
        Task mappingMonitor=Task.CompletedTask;
        async Task WatchMapping(Device d)
        {
            try
            {
                while(!ct.IsCancellationRequested)
                {
                    if(!AllowedNow(d))
                    {
                        Program.Log($"Mapping disabled; disconnecting {d.Name}; reservation drains after physical I/O");
                        sessionStop.Cancel();return;
                    }
                    await Task.Delay(500,ct);
                }
            }
            catch(OperationCanceledException)when(ct.IsCancellationRequested){}
        }
        string? claimed=null;
        SafeFileHandle? handle=null;
        Device? device=null;
        bool discovery=false, full=false;
        string? target=null;
        uint stat=0, exp=0;
        ushort tsih=0;
        bool portalTagSent=false, receiveLimitSent=false;
        int maxBurst=262144;
        int? expectedStage=null;
        ushort? connectionId=null;
        byte[]? initialIsid=null;
        uint? initialCmdSn=null;
        int peerSegment=8192;
        uint nextTag=1;
        void ReleaseDevice()
        {
            if(handle!=null)
            {
                Storage.CloseExclusive(handle);
                handle=null;
                Program.Log($"Exclusive native handle released: {device?.Path}");
            }
            if(claimed!=null){Claims.TryRemove(claimed,out _);claimed=null;}
        }
        Pdu Reply(byte op,Pdu req)
        {
            Pdu p=new();p.H[0]=op;p.H[1]=0x80;
            p.Set(16,req.Get(16));return p;
        }
        void Seq(Pdu p,bool advance=true)
        {
            p.Set(24,stat);if(advance)stat++;
            p.Set(28,exp);p.Set(32,exp);
        }
        async Task<Pdu> Read()
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(config.IoTimeoutSeconds));
            return await Pdu.Read(s,timeout.Token);
        }
        async Task Send(Pdu p)
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(config.IoTimeoutSeconds));
            await p.Send(s,timeout.Token);
        }
        // Keep the same pending read across the idle timer; cancel/restart would lose partial PDUs.
        async Task<Pdu> ReadIdle()
        {
            using var pending=CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task<Pdu> read=Pdu.Read(s,pending.Token);
            try
            {
                if(await Task.WhenAny(read,Task.Delay(TimeSpan.FromSeconds(config.IdleProbeSeconds),pending.Token))==read)
                    return await read;
                ct.ThrowIfCancellationRequested();
                uint tag=nextTag++;
                if(tag==uint.MaxValue)tag=nextTag++;
                Pdu ping=new();ping.H[0]=0x20;ping.H[1]=0x80;
                ping.Set(16,uint.MaxValue);ping.Set(20,tag);Seq(ping,false);
                await Send(ping);
                // A complete valid PDU is also evidence of activity. An outstanding ping reply
                // may arrive during a later command's Data-Out sequence.
                if(await Task.WhenAny(read,Task.Delay(TimeSpan.FromSeconds(config.ProbeTimeoutSeconds),pending.Token))!=read)
                {
                    ct.ThrowIfCancellationRequested();
                    throw new IOException($"Initiator heartbeat timed out after {config.ProbeTimeoutSeconds}s: {remote}");
                }
                return await read;
            }
            finally
            {
                pending.Cancel();
                try{await read;}catch(Exception){}
            }
        }
        async Task HandleNop(Pdu q)
        {
            if(q.Get(16)==uint.MaxValue)return; // target ping echo / status acknowledgement
            Pdu p=Reply(0x20,q);p.Set(20,uint.MaxValue);p.Data=q.Data;Seq(p);await Send(p);
        }
        try
        {
            ChapLogin? chap=null;
            string? loginType=null,loginTarget=null,loginInitiator=null;
            for(int round=0;round<12&&!full;round++)
            {
                Pdu q=await Read();
                if(q.Op!=3)throw new IOException("Expected login");
                var keys=q.Keys();
                bool changed=false;
                if(keys.TryGetValue("SessionType",out string? type))
                {changed|=loginType!=null&&loginType!=type;loginType??=type;discovery=loginType=="Discovery";}
                if(keys.TryGetValue("TargetName",out string? t))
                {changed|=loginTarget!=null&&loginTarget!=t;loginTarget??=t;target=loginTarget;}
                if(keys.TryGetValue("InitiatorName",out string? initiator))
                {changed|=loginInitiator!=null&&loginInitiator!=initiator;loginInitiator??=initiator;}
                if(initialCmdSn==null){initialCmdSn=q.Get(24);exp=initialCmdSn.Value;}
                ushort cid=BinaryPrimitives.ReadUInt16BigEndian(q.H.AsSpan(20,2));
                connectionId??=cid;
                initialIsid??=q.H[8..14];
                Pdu p=Reply(0x23,q);
                Array.Copy(q.H,8,p.H,8,6);
                p.H[2]=0;p.H[3]=0;
                byte flags=q.H[1];
                int csg=(flags>>2)&3,nsg=flags&3;
                bool transit=(flags&0x80)!=0;
                p.H[1]=(byte)(flags&0x8f);
                List<string> response=[];
                // CID is chosen by the initiator and need not be zero on a leading connection.
                // Only a nonzero TSIH denotes a request to join/reinstate an existing session.
                string? rejection=null;
                if(changed||(chap!=null&&loginType=="Discovery"&&!discovery))rejection="Login identity changed";
                else if((flags&0x40)!=0)rejection="Login continuation not supported";
                else if(q.H[3]!=0)rejection="Unsupported minimum protocol version";
                else if(q.H[14]!=0||q.H[15]!=0)rejection="Existing-session login not supported";
                else if(cid!=connectionId||!q.H.AsSpan(8,6).SequenceEqual(initialIsid))rejection="Login connection identity changed";
                else if(q.Get(24)!=initialCmdSn)rejection="Login CmdSN changed";
                else if((csg!=0&&csg!=1)||(expectedStage.HasValue&&csg!=expectedStage.Value)||
                    (transit&&!(nsg==3||(csg==0&&nsg==1))))rejection="Invalid login stage";
                if(keys.TryGetValue("SessionType",out var sessionType)&&sessionType!="Normal"&&sessionType!="Discovery")
                    rejection="Unsupported SessionType";
                bool invalid=rejection!=null;
                Program.Log($"Login request from {remote}: round={round}, CID={cid}, CSG={csg}, NSG={nsg}, transit={transit}, discovery={discovery}, target={target??"(none)"}, keys={string.Join(",",keys.Keys)}");
                // Freeze the session type on the first login PDU (omitted means Normal).
                if(chap==null){loginType??="Normal";chap=new ChapLogin(config.Security,discovery);}
                if(!invalid&&!chap.Process(csg,keys,response,ref transit))
                {invalid=true;rejection="Authentication failed";p.H[36]=2;p.H[37]=1;response.Clear();}
                if(!transit)p.H[1]=(byte)(p.H[1]&0x0c);
                if(transit&&!chap.Complete)
                {invalid=true;rejection="Authentication incomplete";p.H[36]=2;p.H[37]=1;response.Clear();}
                foreach(var (k,v) in keys)
                {
                    string? answer=k switch
                    {
                        "HeaderDigest" or "DataDigest"=>v.Split(',').Contains("None")?"None":"Reject",
                        "MaxConnections"=>"1","InitialR2T"=>"Yes","ImmediateData"=>"No",
                        "MaxBurstLength"=>(maxBurst=Math.Clamp(Parse(v,262144),512,BurstLimit)).ToString(),
                        "FirstBurstLength"=>Math.Min(Parse(v,65536),1024*1024).ToString(),
                        "MaxOutstandingR2T"=>"1","DataPDUInOrder" or "DataSequenceInOrder"=>"Yes",
                        "ErrorRecoveryLevel"=>"0","DefaultTime2Wait"=>Math.Clamp(Parse(v,0),0,3600).ToString(),"DefaultTime2Retain"=>"0",
                        "IFMarker" or "OFMarker"=>"No","IFMarkInt" or "OFMarkInt"=>"Irrelevant",
                        "MaxRecvDataSegmentLength"=>null,
                        "InitiatorName" or "InitiatorAlias" or "TargetName" or "SessionType" or "AuthMethod" or "CHAP_A" or "CHAP_I" or "CHAP_C" or "CHAP_N" or "CHAP_R"=>null,
                        _=>"NotUnderstood"
                    };
                    if(k=="MaxRecvDataSegmentLength")peerSegment=Math.Clamp(Parse(v,8192),512,Segment);
                    if(answer=="Reject"){invalid=true;rejection="No supported value for "+k;}
                    if(answer!=null)response.Add(k+"="+answer);
                }
                if(!discovery&&!portalTagSent)
                {
                    response.Add("TargetPortalGroupTag=1");
                    portalTagSent=true;
                }
                if(csg==1&&!receiveLimitSent)
                {
                    response.Add("MaxRecvDataSegmentLength="+Segment);
                    receiveLimitSent=true;
                }
                expectedStage=transit?nsg:csg;
                if(transit&&nsg==3&&!invalid)
                {
                    if(!discovery)
                    {
                        device=Available().FirstOrDefault(d=>d.Name==target);
                        if(device==null){p.H[36]=2;p.H[37]=3;invalid=true;rejection="Target unavailable or disabled";}
                        else if(!Claims.TryAdd(device.Name,device)){p.H[36]=2;p.H[37]=6;invalid=true;rejection="Target already claimed";}
                        else
                        {
                            claimed=device.Name;
                            try
                            {
                                handle=testOpen!=null?testOpen(device):Storage.OpenExclusive(device);
                                if(handle.IsInvalid||handle.IsClosed)throw new IOException("Invalid exclusive device handle");
                                if(!AllowedNow(device))throw new IOException("Mapping disabled during acquisition");
                                Program.Log($"Exclusive native handle acquired before login: {device.Path}, target={device.Name}");
                                mappingMonitor=Task.Run(()=>WatchMapping(device));
                            }
                            catch(Exception ex)
                            {
                                ReleaseDevice();
                                p.H[36]=3;p.H[37]=1;invalid=true;rejection="Exclusive device acquisition failed: "+ex.Message;
                            }
                        }
                    }
                    if(!invalid)
                    {
                        tsih=(ushort)(1+(uint)Interlocked.Increment(ref nextSession)%65534);
                        BinaryPrimitives.WriteUInt16BigEndian(p.H.AsSpan(14,2),tsih);
                        full=true;
                    }
                }
                if(invalid){if(p.H[36]==0){p.H[36]=2;p.H[37]=0;}p.H[1]=0;}
                Program.Log($"Login response to {remote}: status={p.H[36]:X2}/{p.H[37]:X2}, flags={p.H[1]:X2}, StatSN={stat}, ExpCmdSN={exp}, reason={rejection??"accepted"}, keys={string.Join(",",response.Select(x=>x.Split('=',2)[0]))}");
                if(response.Count>0)p.Text(response);
                Seq(p);
                await Send(p);
                if(invalid)return;
            }
            if(!full){Program.Log($"Login round limit reached for {remote}");return;}
            Program.Log($"Full feature phase entered: {remote}, discovery={discovery}, target={target??"(none)"}");
            while(!ct.IsCancellationRequested)
            {
                Pdu q=discovery?await Read():await ReadIdle();
                bool immediate=(q.H[0]&0x40)!=0;
                if(q.Op!=5&&!immediate)
                {
                    if(q.Get(24)!=exp)throw new IOException("Unexpected CmdSN");
                    exp++;
                }
                switch(q.Op)
                {
                    case 4:
                    {
                        Pdu p=Reply(0x24,q);p.Set(20,uint.MaxValue);
                        List<string> entries=[];
                        if(q.Keys().TryGetValue("SendTargets",out string? filter))
                        {
                            var local=(IPEndPoint)client.Client.LocalEndPoint!;
                            // IPv6 scope IDs are local to each machine; never advertise the server's zone index.
                            string addr=local.AddressFamily==AddressFamily.InterNetworkV6?"["+new IPAddress(local.Address.GetAddressBytes())+"]":local.Address.ToString();
                            foreach(var d in Available().Where(d=>filter=="All"||filter==d.Name))
                            {
                                entries.Add("TargetName="+d.Name);
                                entries.Add("TargetAddress="+addr+":"+local.Port+",1");
                            }
                        }
                        Program.Log($"Text request from {remote}: {entries.Count/2} targets returned");
                        if(entries.Count>0)p.Text(entries);
                        if(p.Data.Length>peerSegment)throw new IOException("Discovery continuation not implemented");
                        Seq(p);await Send(p);break;
                    }
                    case 0:
                    {
                        await HandleNop(q);break;
                    }
                    case 6:
                    {
                        Pdu p=Reply(0x26,q);ReleaseDevice();Seq(p);await Send(p);return;
                    }
                    case 2:
                    {
                        Pdu p=Reply(0x22,q);p.H[2]=5;Seq(p);await Send(p);break; // unsupported TMF
                    }
                    case 1:
                    {
                        if(discovery||device==null||handle==null||handle.IsClosed||handle.IsInvalid)throw new IOException("Not a normal session");
                        bool read=(q.H[1]&0x40)!=0,write=(q.H[1]&0x20)!=0;
                        uint transfer=q.Get(20);
                        if(transfer>MaxTransfer||q.Data.Length!=0||(read&&write)||(!read&&!write&&transfer!=0))
                            throw new IOException("Unsupported transfer");
                        int length=(int)transfer;
                        byte[] payload=write?new byte[length]:[];
                        if(write)
                        {
                            int offset=0;uint r2tsn=0;
                            while(offset<length)
                            {
                                int burst=Math.Min(maxBurst,length-offset);
                                uint tag=nextTag++;
                                Pdu r=Reply(0x31,q);Array.Copy(q.H,8,r.H,8,8);r.Set(20,tag);
                                Seq(r,false);r.Set(36,r2tsn++);r.Set(40,(uint)offset);r.Set(44,(uint)burst);
                                await Send(r);
                                int end=offset+burst;uint dataSN=0;
                                while(offset<end)
                                {
                                    Pdu d=await Read();
                                    if(d.Op==0&&(d.H[0]&0x40)!=0){await HandleNop(d);continue;}
                                    if(d.Op!=5||d.Get(16)!=q.Get(16)||d.Get(20)!=tag||d.Get(36)!=dataSN++||
                                        d.Get(40)!=offset||d.Data.Length==0||d.Data.Length>Segment||d.Data.Length>end-offset||
                                        !d.H.AsSpan(8,8).SequenceEqual(q.H.AsSpan(8,8)))
                                        throw new IOException("Invalid Data-Out");
                                    d.Data.CopyTo(payload,offset);offset+=d.Data.Length;
                                    if(((d.H[1]&0x80)!=0)!=(offset==end))throw new IOException("Invalid final Data-Out");
                                }
                            }
                        }
                        ct.ThrowIfCancellationRequested();
                        if(!AllowedNow(device))throw new IOException("Device mapping disabled");
                        byte[] cdb=q.H[32..48];
                        var clock=System.Diagnostics.Stopwatch.StartNew();
                        ScsiResult result=q.H.AsSpan(8,8).IndexOfAnyExcept((byte)0)>=0
                            ?ScsiResult.Error(5,0x25):testExecute!=null
                                ?testExecute(cdb,read,write,payload,length)
                                :Storage.Execute(device,handle!,cdb,read,write,payload,length);
                        if(config.TraceScsi || result.Status!=0)
                            Program.Log($"SCSI target={device.Name} CDB={Convert.ToHexString(cdb)} direction={(read?"in":write?"out":"none")} requested={length} actual={result.Transferred} returned={result.Data.Length} status={result.Status:X2} sense={Convert.ToHexString(result.Sense)} elapsedMs={clock.ElapsedMilliseconds}");
                        uint datasn=0;
                        int sequenceBytes=0;
                        int dataLength=Math.Min(length,result.Data.Length);
                        for(int offset=0;offset<dataLength;)
                        {
                            int n=Math.Min(Math.Min(peerSegment,maxBurst-sequenceBytes),dataLength-offset);
                            sequenceBytes+=n;
                            bool final=sequenceBytes==maxBurst||offset+n==dataLength;
                            Pdu d=Reply(0x25,q);
                            d.H[1]=(byte)(final?0x80:0);
                            d.Set(20,uint.MaxValue);d.Set(28,exp);d.Set(32,exp);
                            d.Set(36,datasn++);d.Set(40,(uint)offset);
                            d.Data=result.Data.AsSpan(offset,n).ToArray();
                            await Send(d);offset+=n;
                            if(final)sequenceBytes=0;
                        }
                        Pdu p=Reply(0x21,q);p.H[3]=result.Status;
                        p.Set(36,datasn);
                        SetResidual(p,length,result.Transferred);
                        if(result.Sense.Length>0)
                        {
                            p.Data=new byte[2+result.Sense.Length];
                            BinaryPrimitives.WriteUInt16BigEndian(p.Data,(ushort)result.Sense.Length);
                            result.Sense.CopyTo(p.Data,2);
                        }
                        Seq(p);await Send(p);break;
                    }
                    default:throw new IOException("Unsupported opcode "+q.Op);
                }
            }
        }
        finally
        {
            sessionStop.Cancel();
            try{await mappingMonitor;}finally{ReleaseDevice();}
        }
    }
    internal static void SetResidual(Pdu response,int expected,int actual)
    {
        if(actual<0)throw new ArgumentOutOfRangeException(nameof(actual));
        if(actual<expected){response.H[1]|=2;response.Set(44,(uint)(expected-actual));}
        else if(actual>expected){response.H[1]|=4;response.Set(44,(uint)(actual-expected));}
    }
    // Socket-level regression using a simulated target; no physical disk is opened.
    internal static async Task TestChapSocket()
    {
        using var ct=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        string path=Path.GetTempFileName();
        const string iqn="iqn.2026-12.local.iscsitargets:chap-test";
        var cfg=new Config{Security=new SecurityOptions{ChapMode="Mutual",ChapName="initiator",ChapSecret="0123456789ab",
            MutualName="target",MutualSecret="abcdefghijkl",AuthenticateDiscovery=true}};
        int attempts=0;
        var server=new TargetServer(cfg,()=>[new Device(path,"Tape",iqn,"CHAP test",true,"Available")],
            testOpen:d=>{Interlocked.Increment(ref attempts);return File.OpenHandle(d.Path,FileMode.Open,FileAccess.ReadWrite,FileShare.None);});
        var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();
        var sessions=new List<Task>();
        try
        {
            foreach(var mode in new[]{"bypass","wrong","missing-mutual","discovery","mutual","one-way"})
            {
                cfg.Security.ChapMode=mode=="one-way"?"OneWay":"Mutual";
                bool discovery=mode=="discovery";
                bool success=mode is "discovery" or "mutual" or "one-way";
                int before=attempts;
                using var client=new TcpClient();await client.ConnectAsync(IPAddress.Loopback,((IPEndPoint)listener.LocalEndpoint).Port,ct.Token);
                var accepted=await listener.AcceptTcpClientAsync(ct.Token);
                async Task Run(){using(accepted)await server.Session(accepted,ct.Token);}
                var session=Run();sessions.Add(session);
                var stream=client.GetStream();uint expStat=0;
                async Task<Pdu> Login(byte flags,params string[] keys)
                {
                    var q=new Pdu();q.H[0]=0x43;q.H[1]=flags;q.H[8]=0x80;q.H[13]=1;q.Set(16,123);q.Set(24,100);q.Set(28,expStat);q.Text(keys);
                    await q.Send(stream,ct.Token);var r=await Pdu.Read(stream,ct.Token);expStat=r.Get(24)+1;return r;
                }
                var identity=new List<string>{"InitiatorName=iqn.2026-12.local:chap-test","SessionType="+(discovery?"Discovery":"Normal")};
                if(!discovery)identity.Add("TargetName="+iqn);
                if(mode=="bypass")
                {
                    var reject=await Login(0x87,identity.ToArray());
                    if(reject.H[36]!=2||reject.H[37]!=1||attempts!=before)throw new Exception("CHAP bypass reached physical open");
                    await session.WaitAsync(ct.Token);continue;
                }
                identity.Add("AuthMethod=CHAP,None");
                var first=await Login(0x81,identity.ToArray());
                if(first.H[36]!=0||(first.H[1]&0x80)!=0||first.Keys().GetValueOrDefault("AuthMethod")!="CHAP")throw new Exception("CHAP method negotiation");
                var challenge=await Login(0x00,"CHAP_A=5");
                var k=challenge.Keys();
                if(challenge.H[36]!=0||k.GetValueOrDefault("CHAP_A")!="5"||!ChapLogin.Decode(k["CHAP_C"],out var bytes))throw new Exception("CHAP challenge");
                byte id=byte.Parse(k["CHAP_I"]);
                var reverse=System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
                var reply=new List<string>{"CHAP_N=initiator","CHAP_R=0x"+Convert.ToHexString(ChapLogin.Digest(id,mode=="wrong"?"wrong-secret":cfg.Security.ChapSecret,bytes))};
                if(mode is not ("missing-mutual" or "one-way")){reply.Add("CHAP_I=42");reply.Add("CHAP_C=0x"+Convert.ToHexString(reverse));}
                var auth=await Login(0x81,reply.ToArray());
                if(!success)
                {
                    if(auth.H[36]!=2||auth.H[37]!=1||attempts!=before)throw new Exception("Bad CHAP reached physical open");
                    await session.WaitAsync(ct.Token);continue;
                }
                if(auth.H[36]!=0||auth.H[1]!=0x81||attempts!=before)throw new Exception("CHAP security-stage completion");
                if(mode!="one-way"&&(auth.Keys().GetValueOrDefault("CHAP_N")!="target"||
                    auth.Keys().GetValueOrDefault("CHAP_R")!="0x"+Convert.ToHexString(ChapLogin.Digest(42,cfg.Security.MutualSecret,reverse))))
                    throw new Exception("Mutual target response");
                var final=await Login(0x87,"HeaderDigest=None","DataDigest=None");
                if(final.H[36]!=0||attempts!=before+(discovery?0:1))throw new Exception("Authenticated login / exclusive open");
                var logout=new Pdu();logout.H[0]=0x46;logout.H[1]=0x80;logout.Set(16,124);logout.Set(24,100);logout.Set(28,expStat);
                await logout.Send(stream,ct.Token);
                if((await Pdu.Read(stream,ct.Token)).Op!=0x26)throw new Exception("CHAP logout");
                await session.WaitAsync(ct.Token);
            }
        }
        finally
        {
            listener.Stop();
            try{await Task.WhenAll(sessions).WaitAsync(ct.Token);}catch(Exception){}
            File.Delete(path);
        }
    }

    internal static async Task TestNetworkListeners()
    {
        using var ct=new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var endpoints=Socket.OSSupportsIPv6?new[]{IPAddress.Loopback,IPAddress.IPv6Loopback}:new[]{IPAddress.Loopback};
        const string iqn="iqn.2026-12.local.iscsitargets:network-test";
        foreach(bool wildcard in new[]{false,true})
        {
            var reservation=new TcpListener(IPAddress.Loopback,0);
            reservation.Start();
            int port=((IPEndPoint)reservation.LocalEndpoint).Port;
            reservation.Stop();
            var cfg=new Config{BindAddresses=endpoints.Select(a=>a.ToString()).ToArray(),BindAllInterfaces=wildcard,Port=port};
            NetworkPolicy.Validate(cfg);
            // No registry, hardware, or firewall changes; remote clients are denied by the application.
            var server=new TargetServer(cfg,()=>[new Device("test","Tape",iqn,"Synthetic network target",true,"Available")]);
            using var stop=CancellationTokenSource.CreateLinkedTokenSource(ct.Token);
            var run=server.Run(stop.Token);
            try
            {
                if(run.IsCompleted)await run;
                foreach(var address in endpoints)
                {
                    using var client=new TcpClient(address.AddressFamily);
                    await client.ConnectAsync(address,port,ct.Token);
                    var stream=client.GetStream();
                    var login=new Pdu();login.H[0]=0x43;login.H[1]=0x87;login.H[8]=0x80;login.H[13]=1;
                    login.Set(16,123);login.Set(24,100);
                    login.Text(["InitiatorName=iqn.2026-12.local:network-test","SessionType=Discovery","AuthMethod=None","HeaderDigest=None","DataDigest=None"]);
                    await login.Send(stream,ct.Token);
                    var response=await Pdu.Read(stream,ct.Token);
                    if(response.Op!=0x23||response.H[36]!=0)throw new Exception("Network listener login: "+address);
                    var query=new Pdu();query.H[0]=0x44;query.H[1]=0x80;query.Set(16,124);query.Set(20,uint.MaxValue);
                    query.Set(24,100);query.Set(28,response.Get(24)+1);query.Text(["SendTargets=All"]);
                    await query.Send(stream,ct.Token);
                    var result=await Pdu.Read(stream,ct.Token);
                    string portal=address.AddressFamily==AddressFamily.InterNetworkV6?$"[{address}]:{port},1":$"{address}:{port},1";
                    if(result.Op!=0x24||result.Keys().GetValueOrDefault("TargetName")!=iqn||result.Keys().GetValueOrDefault("TargetAddress")!=portal)
                        throw new Exception("Network listener discovery portal: "+address);
                }
            }
            finally{stop.Cancel();await run.WaitAsync(ct.Token);}
        }
    }

    internal static async Task TestDiscovery()
    {
        using var ct=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        const string iqn="iqn.2026-12.local.iscsitargets:test";
        var server=new TargetServer(new Config(),()=>[new Device("test","Tape",iqn,"Test target",true,"Available")]);
        var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        try
        {
            using var client=new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback,((IPEndPoint)listener.LocalEndpoint).Port,ct.Token);
            using var accepted=await listener.AcceptTcpClientAsync(ct.Token);
            var session=server.Session(accepted,ct.Token);
            var stream=client.GetStream();
            Pdu Login(byte flags,string[] keys)
            {
                var q=new Pdu();q.H[0]=0x43;q.H[1]=flags;q.H[8]=0x80;q.H[13]=1;
                q.Set(16,123);q.H[21]=7;q.Set(24,100);q.Text(keys);return q;
            }
            async Task<Pdu> Exchange(Pdu q)
            {
                await q.Send(stream,ct.Token);
                return await Pdu.Read(stream,ct.Token);
            }
            var first=await Exchange(Login(0x81,["InitiatorName=iqn.2026-12.local:test","SessionType=Discovery","AuthMethod=None"]));
            if(first.Op!=0x23||first.H[36]!=0||first.H[1]!=0x81||first.H[14]!=0||first.H[15]!=0||
                first.Keys().GetValueOrDefault("AuthMethod")!="None")throw new Exception("Discovery security login failed");
            var second=Login(0x87,["HeaderDigest=None","DataDigest=None","MaxRecvDataSegmentLength=8192"]);
            second.Set(28,first.Get(24)+1);
            var final=await Exchange(second);
            if(final.Op!=0x23||final.H[36]!=0||final.H[1]!=0x87||(final.H[14]==0&&final.H[15]==0)||
                final.Get(28)!=100||final.Keys().ContainsKey("TargetPortalGroupTag"))
                throw new Exception("Discovery operational login failed");
            var text=new Pdu();text.H[0]=0x44;text.H[1]=0x80;text.Set(16,124);text.Set(20,uint.MaxValue);
            text.Set(24,100);text.Set(28,final.Get(24)+1);text.Text(["SendTargets=All"]);
            var response=await Exchange(text);
            if(response.Op!=0x24||response.Keys().GetValueOrDefault("TargetName")!=iqn)
                throw new Exception("SendTargets failed");
            var logout=new Pdu();logout.H[0]=0x46;logout.H[1]=0x80;logout.Set(16,125);
            logout.Set(24,100);logout.Set(28,response.Get(24)+1);
            if((await Exchange(logout)).Op!=0x26)throw new Exception("Discovery logout failed");
            await session.WaitAsync(ct.Token);
        }
        finally{listener.Stop();}
    }
    internal static async Task TestTapeTransfers()
    {
        using var ct=new CancellationTokenSource(TimeSpan.FromSeconds(45));
        const string iqn="iqn.2026-12.local.iscsitargets:synthetic-tape";
        const int burst=1024*1024, segment=128*1024, total=2*burst+17;
        byte[] pattern=new byte[total];
        for(int i=0;i<pattern.Length;i++)pattern[i]=(byte)(i*31+7);
        int writes=0,reads=0;
        var server=new TargetServer(new Config(),()=>[new Device("test","Tape",iqn,"Synthetic tape",true,"Available")],
            (cdb,read,write,payload,expected)=>
            {
                if(expected!=total)throw new Exception("Unexpected transfer length");
                if(write&&cdb[0]==0x0A){if(!payload.SequenceEqual(pattern))throw new Exception("Write payload mismatch");writes++;return new(0,[],[],total);}
                if(read&&cdb[0]==0x08){reads++;return new(2,pattern[..(total-9)],[0xF0,0,0x20,0,0,0,9,10,0,0,0,0,0,0,0,0,0,0],total-9);}
                throw new Exception("Unexpected test command");
            },_=>File.OpenHandle(Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N")),FileMode.CreateNew,
                FileAccess.ReadWrite,FileShare.None,FileOptions.DeleteOnClose));
        var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        try
        {
            using var client=new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback,((IPEndPoint)listener.LocalEndpoint).Port,ct.Token);
            using var accepted=await listener.AcceptTcpClientAsync(ct.Token);
            var session=server.Session(accepted,ct.Token);
            var stream=client.GetStream();
            async Task Send(Pdu p)=>await p.Send(stream,ct.Token);
            async Task<Pdu> Read()=>await Pdu.Read(stream,ct.Token);
            var login=new Pdu();login.H[0]=0x43;login.H[1]=0x87;login.H[8]=0x80;login.H[13]=1;
            login.Set(16,1);login.Set(24,100);
            login.Text(["InitiatorName=iqn.2026-12.local:test","SessionType=Normal","TargetName="+iqn,
                "HeaderDigest=None","DataDigest=None","InitialR2T=Yes","ImmediateData=No","MaxBurstLength="+burst,
                "MaxRecvDataSegmentLength="+segment]);
            await Send(login);var lr=await Read();
            if(lr.Op!=0x23||lr.H[36]!=0||lr.Keys().GetValueOrDefault("MaxBurstLength")!=burst.ToString())
                throw new Exception("Tape login/negotiation failed");
            Pdu Command(bool write,uint tag,uint cmdsn,uint expstat)
            {
                Pdu p=new();p.H[0]=1;p.H[1]=(byte)(write?0xA0:0xC0);
                p.Set(16,tag);p.Set(20,total);p.Set(24,cmdsn);p.Set(28,expstat);p.H[32]=(byte)(write?0x0A:0x08);
                p.H[34]=(byte)(total>>16);p.H[35]=unchecked((byte)(total>>8));p.H[36]=unchecked((byte)total);return p;
            }
            await Send(Command(true,2,100,lr.Get(24)+1));
            int offset=0;uint r2tsn=0;
            while(offset<total)
            {
                var r=await Read();int n=Math.Min(burst,total-offset);
                if(r.Op!=0x31||r.Get(36)!=r2tsn++||r.Get(40)!=offset||r.Get(44)!=n)throw new Exception("R2T boundary");
                int end=offset+n;uint sn=0;
                while(offset<end)
                {
                    int count=Math.Min(segment,end-offset);
                    var d=new Pdu();d.H[0]=5;d.H[1]=(byte)(offset+count==end?0x80:0);
                    d.Set(16,2);d.Set(20,r.Get(20));d.Set(28,r.Get(24));d.Set(36,sn++);d.Set(40,(uint)offset);
                    d.Data=pattern.AsSpan(offset,count).ToArray();await Send(d);offset+=count;
                }
            }
            var wr=await Read();if(wr.Op!=0x21||wr.H[3]!=0||writes!=1)throw new Exception("Tape write response");
            await Send(Command(false,3,101,wr.Get(24)+1));
            offset=0;int seqBytes=0;uint datasn=0;
            while(offset<total-9)
            {
                var d=await Read();seqBytes+=d.Data.Length;
                if(d.Op!=0x25||d.Get(36)!=datasn++||d.Get(40)!=offset||d.Data.Length>segment||
                   seqBytes>burst||!d.Data.AsSpan().SequenceEqual(pattern.AsSpan(offset,d.Data.Length)))throw new Exception("Data-In framing");
                offset+=d.Data.Length;
                bool end=seqBytes==burst||offset==total-9;
                if(((d.H[1]&0x80)!=0)!=end)throw new Exception("Data-In sequence final flag");
                if(end)seqBytes=0;
            }
            var rr=await Read();
            if(rr.Op!=0x21||rr.H[3]!=2||(rr.H[1]&6)!=2||rr.Get(44)!=9||rr.Get(36)!=datasn||
                rr.Data.Length!=20||rr.Data[2]!=0xF0||reads!=1)throw new Exception("Tape residual/sense response");
            var overflow=new Pdu();SetResidual(overflow,100,107);
            if((overflow.H[1]&6)!=4||overflow.Get(44)!=7)throw new Exception("Overflow residual");
            var logout=new Pdu();logout.H[0]=0x46;logout.H[1]=0x80;logout.Set(16,4);logout.Set(24,102);logout.Set(28,rr.Get(24)+1);
            await Send(logout);if((await Read()).Op!=0x26)throw new Exception("Tape logout");
            await session.WaitAsync(ct.Token);
        }
        finally{listener.Stop();}
    }
    // Real Windows share-mode enforcement on a disposable file, plus socket-level login lifecycle.
    // No physical device or privileged storage operation is required for this regression.
    internal static async Task TestExclusiveLogin()
    {
        using var ct=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        const string iqn="iqn.2026-12.local.iscsitargets:exclusive-test";
        string path=Path.GetTempFileName();
        int attempts=0;
        var server=new TargetServer(new Config(),()=>[new Device(path,"Tape",iqn,"Exclusive test",true,"Available")],
            testOpen:d=>{Interlocked.Increment(ref attempts);return File.OpenHandle(d.Path,FileMode.Open,FileAccess.ReadWrite,FileShare.None);});
        var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        var clients=new List<TcpClient>();
        var tasks=new List<Task>();
        try
        {
            async Task<(TcpClient Client,Task Session,Pdu Response)> Login(bool discovery=false)
            {
                var client=new TcpClient();clients.Add(client);
                await client.ConnectAsync(IPAddress.Loopback,((IPEndPoint)listener.LocalEndpoint).Port,ct.Token);
                var accepted=await listener.AcceptTcpClientAsync(ct.Token);
                async Task Run(){using(accepted)await server.Session(accepted,ct.Token);}
                var session=Run();tasks.Add(session);
                var p=new Pdu();p.H[0]=0x43;p.H[1]=0x87;p.H[8]=0x80;p.H[13]=1;
                p.Set(16,1);p.Set(24,100);
                p.Text(discovery?["InitiatorName=iqn.2026-12.local:test","SessionType=Discovery","HeaderDigest=None","DataDigest=None"]:
                    ["InitiatorName=iqn.2026-12.local:test","SessionType=Normal","TargetName="+iqn,"HeaderDigest=None","DataDigest=None"]);
                await p.Send(client.GetStream(),ct.Token);
                return (client,session,await Pdu.Read(client.GetStream(),ct.Token));
            }
            async Task Logout(TcpClient client,Task session,Pdu lr)
            {
                var p=new Pdu();p.H[0]=0x46;p.H[1]=0x80;p.Set(16,2);p.Set(24,100);p.Set(28,lr.Get(24)+1);
                await p.Send(client.GetStream(),ct.Token);
                if((await Pdu.Read(client.GetStream(),ct.Token)).Op!=0x26)throw new Exception("Logout failed");
                await session.WaitAsync(ct.Token);
                client.Dispose();
            }
            using(File.OpenHandle(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
            {
                var discovery=await Login(true);
                if(discovery.Response.H[36]!=0||attempts!=0)throw new Exception("Discovery attempted exclusive open");
                await Logout(discovery.Client,discovery.Session,discovery.Response);
                var busy=await Login();
                if(busy.Response.H[36]!=3||busy.Response.H[37]!=1||busy.Response.H[14]!=0||busy.Response.H[15]!=0||
                    (busy.Response.H[1]&0x80)!=0||attempts!=1)throw new Exception("Busy device accepted normal login");
                await busy.Session.WaitAsync(ct.Token);busy.Client.Dispose();
            }
            var first=await Login();
            if(first.Response.H[36]!=0||(first.Response.H[14]==0&&first.Response.H[15]==0)||attempts!=2)
                throw new Exception("Exclusive acquisition did not precede successful login");
            bool denied=false;
            try{using var other=File.OpenHandle(path,FileMode.Open,FileAccess.ReadWrite,FileShare.ReadWrite);}
            catch(IOException){denied=true;}
            if(!denied)throw new Exception("Local open succeeded during normal session");
            var second=await Login();
            if(second.Response.H[36]==0||attempts!=2)throw new Exception("Duplicate session acquired device");
            await second.Session.WaitAsync(ct.Token);second.Client.Dispose();
            await Logout(first.Client,first.Session,first.Response);
            using(File.OpenHandle(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None)){}
            var reconnect=await Login();
            if(reconnect.Response.H[36]!=0||attempts!=3)throw new Exception("Reconnect failed");
            reconnect.Client.Dispose();
            try{await reconnect.Session.WaitAsync(ct.Token);}catch(IOException){}
            using(File.OpenHandle(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None)){}
        }
        finally
        {
            listener.Stop();
            foreach(var client in clients)client.Dispose();
            try{await Task.WhenAll(tasks).WaitAsync(ct.Token);}catch(Exception){}
            File.Delete(path);
        }
    }
    internal static async Task TestIdleTimeout()
    {
        using var ct=new CancellationTokenSource(TimeSpan.FromSeconds(25));
        foreach(string kind in new[]{"Tape","Disk","Changer"})
        {
            string path=Path.GetTempFileName();
            string iqn="iqn.2026-12.local.iscsitargets:timeout-"+kind.ToLowerInvariant();
            var server=new TargetServer(new Config{IdleProbeSeconds=1,ProbeTimeoutSeconds=1,IoTimeoutSeconds=5},
                ()=>[new Device(path,kind,iqn,"Timeout test",true,"Available")],
                testOpen:d=>File.OpenHandle(d.Path,FileMode.Open,FileAccess.ReadWrite,FileShare.None));
            var listener=new TcpListener(IPAddress.Loopback,0);
            listener.Start();
            try
            {
                using var client=new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback,((IPEndPoint)listener.LocalEndpoint).Port,ct.Token);
                using var accepted=await listener.AcceptTcpClientAsync(ct.Token);
                var session=server.Session(accepted,ct.Token);
                var stream=client.GetStream();
                var login=new Pdu();login.H[0]=0x43;login.H[1]=0x87;login.H[8]=0x80;login.H[13]=1;
                login.Set(16,1);login.Set(24,100);
                login.Text(["InitiatorName=iqn.2026-12.local:test","SessionType=Normal","TargetName="+iqn,"HeaderDigest=None","DataDigest=None"]);
                await login.Send(stream,ct.Token);
                var lr=await Pdu.Read(stream,ct.Token);
                if(lr.H[36]!=0)throw new Exception("Timeout test login");
                var ping=await Pdu.Read(stream,ct.Token);
                if(ping.Op!=0x20||ping.Get(16)!=uint.MaxValue||ping.Get(20)==uint.MaxValue||ping.Get(24)!=lr.Get(24)+1)
                    throw new Exception("Heartbeat framing");
                var pong=new Pdu();pong.H[0]=0x40;pong.H[1]=0x80;pong.Set(16,uint.MaxValue);
                pong.Set(20,ping.Get(20));pong.Set(24,100);pong.Set(28,ping.Get(24));
                await pong.Send(stream,ct.Token);
                var second=await Pdu.Read(stream,ct.Token);
                if(second.Op!=0x20||second.Get(20)==ping.Get(20)||second.Get(24)!=ping.Get(24))
                    throw new Exception("Responsive idle initiator was not retained");
                bool denied=false;
                try{using var other=File.OpenHandle(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None);}
                catch(IOException){denied=true;}
                if(!denied)throw new Exception("Heartbeat released live device");
                // Leave TCP connected but stop answering probes.
                bool timedOut=false;
                try{await session.WaitAsync(ct.Token);}
                catch(IOException ex)when(ex.Message.Contains("heartbeat timed out")){timedOut=true;}
                if(!timedOut)throw new Exception("Unresponsive initiator did not expire");
                using(File.OpenHandle(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None)){}
            }
            finally{listener.Stop();File.Delete(path);}
        }
    }
    internal static async Task TestMappingRevocation()
    {
        using var ct=new CancellationTokenSource(TimeSpan.FromSeconds(25));
        string path=Path.GetTempFileName();
        const string iqn="iqn.2026-12.local.iscsitargets:map-test";
        int enabled=1;
        var server=new TargetServer(new Config(),()=>[new Device(path,"Tape",iqn,"Mapping test",true,"Available")],
            testOpen:d=>File.OpenHandle(d.Path,FileMode.Open,FileAccess.ReadWrite,FileShare.None),
            testAllowed:_=>Volatile.Read(ref enabled)==1);
        var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();
        try
        {
            async Task<(TcpClient Client,Task Session,Pdu Response)> Login()
            {
                var client=new TcpClient();await client.ConnectAsync(IPAddress.Loopback,((IPEndPoint)listener.LocalEndpoint).Port,ct.Token);
                var accepted=await listener.AcceptTcpClientAsync(ct.Token);
                async Task Run(){using(accepted)await server.Session(accepted,ct.Token);}
                var task=Run();
                var p=new Pdu();p.H[0]=0x43;p.H[1]=0x87;p.H[8]=0x80;p.H[13]=1;p.Set(16,1);p.Set(24,100);
                p.Text(["InitiatorName=iqn.2026-12.local:test","SessionType=Normal","TargetName="+iqn,"HeaderDigest=None","DataDigest=None"]);
                await p.Send(client.GetStream(),ct.Token);
                return (client,task,await Pdu.Read(client.GetStream(),ct.Token));
            }
            var first=await Login();
            using(first.Client)
            {
                if(first.Response.H[36]!=0)throw new Exception("Enabled target login");
                Volatile.Write(ref enabled,0);
                try{await first.Session.WaitAsync(ct.Token);}
                catch(Exception ex)when(ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException){}
                if(Claims.ContainsKey(iqn))throw new Exception("Mapping revocation did not release claim");
                using(File.OpenHandle(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None)){}
            }
            var blocked=await Login();
            using(blocked.Client){if(blocked.Response.H[36]==0)throw new Exception("Disabled target accepted login");await blocked.Session.WaitAsync(ct.Token);}
            Volatile.Write(ref enabled,1);
            var again=await Login();
            using(again.Client)
            {
                if(again.Response.H[36]!=0)throw new Exception("Re-enabled target login");
                again.Client.Dispose();
                try{await again.Session.WaitAsync(ct.Token);}catch(IOException){}
            }
        }
        finally{listener.Stop();File.Delete(path);}
    }
    static int Parse(string v,int fallback)=>int.TryParse(v,out int n)&&n>0?n:fallback;
}
