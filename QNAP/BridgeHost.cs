using System.Text.Json;
namespace IscsiTargets;
internal sealed class BridgeHost(Config initial)
{
    readonly SemaphoreSlim gate=new(1);
    CancellationToken serviceToken;
    CancellationTokenSource? listenerStop;
    Task? listener;
    Config config=initial;
    string status="Starting";
    internal string Status=>Volatile.Read(ref status);
    internal static string Revision(Config c)=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(c,ConfigJson.Default.Config)));
    void Start(Config c)
    {
        listenerStop=CancellationTokenSource.CreateLinkedTokenSource(serviceToken);
        try
        {
            listener=new TargetServer(c).Run(listenerStop.Token);
            if(listener.IsCompleted)listener.GetAwaiter().GetResult();
            status="Listening on TCP "+c.Port;
            _=listener.ContinueWith(t=>{if(t.IsFaulted){status="Target listener failed; inspect service.log";Program.Log(t.Exception!.ToString());}},TaskScheduler.Default);
        }
        catch{listenerStop.Dispose();listenerStop=null;throw;}
    }
    async Task Stop()
    {
        listenerStop?.Cancel();
        try{if(listener!=null)await listener;}
        catch(OperationCanceledException){}
        catch(Exception ex){Program.Log("Listener stopped: "+ex.Message);}
        finally{listenerStop?.Dispose();listenerStop=null;listener=null;}
    }
    internal async Task Apply(Config next,string revision,bool mappingOnly)
    {
        await gate.WaitAsync(serviceToken);
        try
        {
            var old=Config.Load();
            if(Revision(old)!=revision)throw new IOException("Settings changed; reload before applying.");
            next.Validate();
            if(mappingOnly){Config.Save(next);return;}
            if(NetworkPolicy.MissingAddresses(next).Length!=0)throw new IOException("Selected local addresses are unavailable.");
            status="Draining active iSCSI sessions";
            await Stop();
            serviceToken.ThrowIfCancellationRequested();
            try{Config.Save(next);config=next;Start(next);}
            catch(Exception first)
            {
                await Stop();
                Config.Save(old);config=old;
                try{Start(old);}catch(Exception ex){status="Rollback listener failed; inspect logs";Program.Log(ex.Message);}
                throw new IOException("Network/security update failed; previous settings restored: "+first.Message,first);
            }
        }
        finally{gate.Release();}
    }
    internal async Task Run(CancellationToken token)
    {
        serviceToken=token;
        try
        {
            // Keep the configuration UI available to repair an invalid target binding.
            try{Start(config);}catch(Exception ex){status="Target listener failed: "+ex.Message;Program.Log(status);}
            await new AdminWeb(this,config).Run(token);
        }
        finally
        {
            await gate.WaitAsync();
            try{await Stop();}finally{gate.Release();}
        }
    }
}
