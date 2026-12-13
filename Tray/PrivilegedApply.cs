using System.Diagnostics;
using System.Security.Principal;

namespace IscsiBridgeWin.Tray;
internal static class PrivilegedApply
{
    internal static bool IsAdmin()
    {
        using var identity=WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
    internal static string ServiceExe=>Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"..","iSCSI-Bridge-Win.exe"));
    internal static async Task<bool> Invoke(IEnumerable<string> args)
    {
        var psi=new ProcessStartInfo(Environment.ProcessPath!){UseShellExecute=true};
        if(!IsAdmin())psi.Verb="runas";
        psi.ArgumentList.Add("--apply");
        foreach(var arg in args)psi.ArgumentList.Add(arg);
        try
        {
            using var proc=Process.Start(psi)??throw new IOException("Cannot launch administrator helper.");
            await proc.WaitForExitAsync();
            return proc.ExitCode==0;
        }
        catch(System.ComponentModel.Win32Exception e)when(e.NativeErrorCode==1223){return false;}
    }
    internal static int RunHelper(string[] args)
    {
        try
        {
            if(!IsAdmin())throw new UnauthorizedAccessException("Administrator approval required.");
            if(args.FirstOrDefault() is not ("--apply-mappings" or "--configure-network-if"))
                throw new ArgumentException("Invalid privileged operation.");
            var psi=new ProcessStartInfo(ServiceExe){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
            foreach(var arg in args)psi.ArgumentList.Add(arg);
            using var p=Process.Start(psi)??throw new IOException("Cannot start configuration helper.");
            var stdout=p.StandardOutput.ReadToEndAsync();var stderr=p.StandardError.ReadToEndAsync();
            p.WaitForExit();
            MessageBox.Show(stdout.GetAwaiter().GetResult()+Environment.NewLine+stderr.GetAwaiter().GetResult(),
                "iSCSI-Bridge-Win",MessageBoxButtons.OK,p.ExitCode==0?MessageBoxIcon.Information:MessageBoxIcon.Error);
            return p.ExitCode;
        }
        catch(Exception e){MessageBox.Show(e.Message,"iSCSI-Bridge-Win",MessageBoxButtons.OK,MessageBoxIcon.Error);return 1;}
    }
}
