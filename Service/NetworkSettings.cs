using System.Net;
using System.ServiceProcess;
using System.Security.Principal;
using System.Diagnostics;

namespace IscsiBridgeWin;
internal static class NetworkSettings
{
    const string LegacyRuleName="iSCSI Bridge managed inbound TCP {38A40C29-FCF8-49DD-B048-D6D18DD9A762}";
    const string RuleName="iSCSI-Bridge-Win managed inbound TCP {38A40C29-FCF8-49DD-B048-D6D18DD9A762}";
    static dynamic Com(string progId)=>Activator.CreateInstance(Type.GetTypeFromProgID(progId,true)!)!;
    static void Admin()
    {
        using var id=WindowsIdentity.GetCurrent();
        if(!new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator))throw new UnauthorizedAccessException("Run as administrator.");
    }
    internal static void RemoveFirewall()
    {
        Admin();
        dynamic policy=Com("HNetCfg.FwPolicy2");
        policy.Rules.Remove(RuleName);
        policy.Rules.Remove(LegacyRuleName);
        RunIpsec(null);
    }
    internal static void SyncFirewall(Config c)
    {
        NetworkPolicy.Validate(c);c.Security.Validate();
        var scope=NetworkPolicy.RemoteScope(c);
        try
        {
            dynamic policy=Com("HNetCfg.FwPolicy2");
            policy.Rules.Remove(RuleName);
            policy.Rules.Remove(LegacyRuleName);
            RunIpsec(c);
            if(c.Security.IpsecMode!="Off"||scope.Length==0)return; // loopback/empty authorization: no inbound allow rule
            dynamic rule=Com("HNetCfg.FWRule");
            rule.Name=RuleName;
            rule.Description="Managed by iSCSI-Bridge-Win. Configured local IPs, TCP port and authorized remote initiator scope.";
            rule.ApplicationName=Environment.ProcessPath!;
            rule.Protocol=6;
            rule.LocalPorts=c.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            rule.LocalAddresses=NetworkPolicy.LocalScope(c);
            rule.RemoteAddresses=string.Join(",",scope);
            rule.Direction=1; // inbound
            rule.Action=1; // allow
            rule.Profiles=NetworkPolicy.Profiles(c);
            rule.EdgeTraversal=false;
            rule.Enabled=true;
            policy.Rules.Add(rule);
            if((int)policy.LocalPolicyModifyState!=0)
                Program.Log("Warning: Windows Firewall Group Policy or inbound-block policy may override the managed rule.");
            Program.Log($"Firewall rule configured: {NetworkPolicy.LocalScope(c)} port {c.Port}; remote={string.Join(",",scope)}; profiles={rule.Profiles}");
        }
        catch(Exception ex)
        {
            Program.Log("Firewall configuration failed: "+ex.Message);
            if(scope.Length!=0||c.Security.IpsecMode!="Off")throw new IOException("Cannot configure Windows Firewall for remote iSCSI. Check firewall service and policy.",ex);
            // Local-only listening remains safe if the firewall service is unavailable.
        }
    }
    static void RunIpsec(Config? c)
    {
        // Secrets are passed via redirected stdin, never arguments, output or a temp file.
        var script=Path.Combine(AppContext.BaseDirectory,"Configure-Ipsec.ps1");
        var psi=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe"))
        {UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(var arg in new[]{"-NoProfile","-NonInteractive","-ExecutionPolicy","Bypass","-File",script})psi.ArgumentList.Add(arg);
        using var process=Process.Start(psi)??throw new IOException("Cannot start IPsec policy helper.");
        var stdout=process.StandardOutput.ReadToEndAsync();var stderr=process.StandardError.ReadToEndAsync();
        var scope=c==null?Array.Empty<string>():NetworkPolicy.RemoteScope(c);
        var payload=new{mode=c?.Security.IpsecMode??"Off",key=c?.Security.IpsecKey??"",
            local=c==null?"*":NetworkPolicy.LocalScope(c),remote=scope,port=c?.Port??3260,
            publicProfile=c?.AllowPublicNetwork??false,program=Environment.ProcessPath};
        process.StandardInput.Write(System.Text.Json.JsonSerializer.Serialize(payload));process.StandardInput.Close();
        if(!process.WaitForExit(60000)){process.Kill(true);throw new IOException("IPsec policy helper timed out.");}
        // Do not print command output: Windows diagnostics can contain authentication data.
        _=stdout.GetAwaiter().GetResult();_=stderr.GetAwaiter().GetResult();
        if(process.ExitCode!=0)throw new IOException("Windows IPsec/firewall policy update failed; check NetSecurity and IPsec services.");
    }
    internal static void ApplySecurity(SecurityUpdate update)
    {
        Admin();
        if(update.Options==null)throw new ArgumentException("Missing security configuration.");
        update.Options.Validate();
        ApplyCore((old,next)=>{
            if(old.Security.Revision()!=update.Revision)throw new IOException("Security settings changed. Reopen settings.");
            next.Security=update.Options;
        });
    }
    internal static void Apply(string bind,int port,bool publicProfile,IEnumerable<string> clients,string? expectedRevision=null)
    {
        Admin();
        ApplyCore((old,next)=>{
            if(expectedRevision!=null&&NetworkView.From(old).Token()!=expectedRevision)
                throw new IOException("Network settings changed. Refresh before applying.");
            next.BindAllInterfaces=bind=="*";
            next.BindAddresses=next.BindAllInterfaces?[]:bind.Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries).Select(a=>NetworkPolicy.Parse(a).ToString()).Distinct().ToArray();
            next.BindAddress=next.BindAddresses.FirstOrDefault()??"127.0.0.1";
            next.Port=port;next.AllowPublicNetwork=publicProfile;
            var supplied=clients.ToArray();
            next.AllowAnyClient=supplied.Contains("*");
            if(next.AllowAnyClient&&supplied.Length!=1)throw new ArgumentException("Use * alone for any initiator.");
            next.AllowedClients=next.AllowAnyClient?[]:supplied.Select(a=>NetworkPolicy.ParseClient(a).Canonical).Distinct().ToArray();
        });
    }
    static void ApplyCore(Action<Config,Config> change)
    {
        using var mutex=new Mutex(false,@"Global\IscsiBridgeWinNetworkSettings");
        bool locked=false;
        try
        {
            try{locked=mutex.WaitOne(TimeSpan.FromSeconds(5));}catch(AbandonedMutexException){locked=true;}
            if(!locked)throw new IOException("Another network configuration is in progress.");
            var old=Config.Load(validateNetwork:false);
            var next=Config.Load(validateNetwork:false);
            change(old,next);
            next.Security.Validate();
            NetworkPolicy.Validate(next);
            var missing=NetworkPolicy.MissingAddresses(next);
            if(missing.Length!=0)throw new IOException("Selected IPs are not currently assigned to active local interfaces: "+string.Join(", ",missing.Select(a=>a.ToString())));
            using var service=new ServiceController("iSCSI-Bridge-Win");
            var state=service.Status;
            if(state!=ServiceControllerStatus.Running&&state!=ServiceControllerStatus.Stopped)
                throw new IOException("Service is transitioning; wait for it to finish before configuring networking.");
            bool running=state==ServiceControllerStatus.Running;
            if(running)
            {
                service.Stop();
                service.WaitForStatus(ServiceControllerStatus.Stopped,TimeSpan.FromMinutes(5));
            }
            try
            {
                // Save only after the old listener is stopped; never expose old settings under a new rule.
                Config.Save(next);
                SyncFirewall(next);
                service.Start();
                service.WaitForStatus(ServiceControllerStatus.Running,TimeSpan.FromSeconds(90));
            }
            catch(Exception primary)
            {
                try
                {
                    service.Refresh();
                    if(service.Status!=ServiceControllerStatus.Stopped)
                    {
                        service.Stop();
                        service.WaitForStatus(ServiceControllerStatus.Stopped,TimeSpan.FromMinutes(5));
                    }
                    Config.Save(old);
                    if(running){SyncFirewall(old);service.Start();service.WaitForStatus(ServiceControllerStatus.Running,TimeSpan.FromSeconds(90));}
                    else RemoveFirewall();
                }
                catch(Exception rollback){throw new IOException($"Network update failed: {primary.Message}. Rollback also failed: {rollback.Message}. Check service and config.json.",primary);}
                throw new IOException("Network update failed; prior configuration restored: "+primary.Message,primary);
            }
            Console.WriteLine($"Saved listeners {string.Join(", ",NetworkPolicy.ListenAddresses(next).Select(a=>a.ToString()))}; port {next.Port}; authorized initiators: {(next.AllowAnyClient?"ANY":string.Join(", ",next.AllowedClients))}.");
            Console.WriteLine(running?"Service restarted with updated network settings.":"Service started with updated network settings.");
            if(NetworkPolicy.RemoteScope(next).Length!=0)
            {
                try
                {
                    dynamic policy=Com("HNetCfg.FwPolicy2");
                    if((int)policy.LocalPolicyModifyState!=0)
                        Console.WriteLine("WARNING: Group Policy or inbound-block policy may override this firewall rule.");
                }
                catch(Exception ex){Console.WriteLine("WARNING: Could not inspect effective firewall policy: "+ex.Message);}
            }
        }
        finally{if(locked)mutex.ReleaseMutex();}
    }
}
