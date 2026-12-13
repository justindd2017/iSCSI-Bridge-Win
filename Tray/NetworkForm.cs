using System.Diagnostics;
using System.Net;
using IscsiTargets;

namespace IscsiTargetsTray;
internal sealed class NetworkForm:Form
{
    sealed record Choice(IPAddress Address,string Label){public override string ToString()=>Label;}
    readonly ComboBox binding=new(){DropDownStyle=ComboBoxStyle.DropDownList,Dock=DockStyle.Fill};
    readonly NumericUpDown port=new(){Minimum=1,Maximum=65535,Value=3260,Dock=DockStyle.Fill};
    readonly TextBox clients=new(){Multiline=true,ScrollBars=ScrollBars.Vertical,Dock=DockStyle.Fill};
    readonly CheckBox publicNetwork=new(){Text="Also allow listed clients on Public network profiles",AutoSize=true};
    readonly TextBox output=new(){ReadOnly=true,Multiline=true,ScrollBars=ScrollBars.Vertical,Dock=DockStyle.Fill};
    readonly Button apply=new(){Text="Apply network settings",AutoSize=true};
    readonly Button reload=new(){Text="Refresh interfaces / settings",AutoSize=true};
    bool busy;
    public NetworkForm()
    {
        Text="iSCSI Bridge — Network and firewall";
        MinimumSize=new Size(660,490);Size=new Size(790,550);StartPosition=FormStartPosition.CenterScreen;
        var panel=new TableLayoutPanel{Dock=DockStyle.Fill,Padding=new Padding(12),ColumnCount=2,RowCount=7};
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,155));panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        for(int i=0;i<7;i++)panel.RowStyles.Add(new RowStyle(i==2||i==5?SizeType.Percent:SizeType.Absolute,i==2?50:i==5?50:i==4?64:36));
        void LabelAt(string text,int row)=>panel.Controls.Add(new Label{Text=text,Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft},0,row);
        LabelAt("Local interface / IP",0);panel.Controls.Add(binding,1,0);
        LabelAt("TCP port",1);panel.Controls.Add(port,1,1);
        LabelAt("Authorized remote IPs\n(one per line)",2);panel.Controls.Add(clients,1,2);
        panel.Controls.Add(publicNetwork,1,3);
        var hint=new Label{Text="Only listed client IPs are permitted. Loopback remains available. A scoped Windows Firewall rule is maintained automatically. Network changes start or restart the service: unmount and disconnect all devices first.",Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft};
        panel.Controls.Add(hint,0,4);panel.SetColumnSpan(hint,2);
        panel.Controls.Add(output,0,5);panel.SetColumnSpan(output,2);
        var buttons=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.RightToLeft};buttons.Controls.Add(apply);buttons.Controls.Add(reload);panel.Controls.Add(buttons,0,6);panel.SetColumnSpan(buttons,2);
        Controls.Add(panel);
        reload.Click+=(_,_)=>LoadSettings();
        apply.Click+=async(_,_)=>await Apply();
        binding.SelectedIndexChanged+=(_,_)=>UpdateControls();
        FormClosing+=(_,e)=>{if(busy)e.Cancel=true;};
        LoadSettings();
    }
    void UpdateControls()
    {
        bool remote=binding.SelectedItem is Choice c&&!IPAddress.IsLoopback(c.Address);
        clients.Enabled=remote&&!busy;publicNetwork.Enabled=remote&&!busy;
        apply.Enabled=!busy&&binding.SelectedItem is Choice;
    }
    void LoadSettings()
    {
        try
        {
            // Read the raw persisted configuration so a stale/legacy wildcard can be corrected in the UI.
            var c=File.Exists(Config.FilePath)?System.Text.Json.JsonSerializer.Deserialize<Config>(File.ReadAllText(Config.FilePath))??new Config():new Config();
            binding.Items.Clear();
            foreach(var i in NetworkPolicy.Interfaces())binding.Items.Add(new Choice(i.Address,i.Label));
            int index=-1;
            for(int i=0;i<binding.Items.Count;i++)if(((Choice)binding.Items[i]).Address.ToString()==c.BindAddress){index=i;break;}
            binding.SelectedIndex=index;
            port.Value=Math.Clamp(c.Port,1,65535);
            clients.Text=string.Join(Environment.NewLine,c.AllowedClients??[]);
            publicNetwork.Checked=c.AllowPublicNetwork;
            output.Text=index<0?"Saved local IP is unavailable or wildcard. Select an active interface explicitly.":"Saved settings loaded. Select an interface and enter exact initiator IP addresses.";
        }
        catch(Exception e){output.Text=e.Message;}
        UpdateControls();
    }
    async Task Apply()
    {
        if(binding.SelectedItem is not Choice choice)return;
        try
        {
            var addresses=IPAddress.IsLoopback(choice.Address)?Array.Empty<string>():clients.Text.Split(new[]{' ', ',', ';','\r','\n','\t'},StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
            var proposed=new Config{BindAddress=choice.Address.ToString(),Port=(int)port.Value,AllowedClients=addresses,AllowPublicNetwork=publicNetwork.Checked};
            NetworkPolicy.Validate(proposed);
            if(!IPAddress.IsLoopback(choice.Address)&&addresses.Length==0)
                throw new ArgumentException("Enter at least one authorized remote initiator IP, or select local-only.");
            if(MessageBox.Show("Applying network settings starts or restarts the service and disconnects any iSCSI clients. Confirm that all filesystems are unmounted and clients disconnected.","Apply network configuration",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            busy=true;binding.Enabled=false;port.Enabled=false;reload.Enabled=false;UpdateControls();
            output.Text="Applying network settings and firewall; waiting for the service to drain...";
            string exe=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"..","IscsiTargets.exe"));
            var psi=new ProcessStartInfo(exe){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
            foreach(string arg in new[]{"--configure-network",proposed.BindAddress,proposed.Port.ToString(),proposed.AllowPublicNetwork?"all":"private"}.Concat(addresses))psi.ArgumentList.Add(arg);
            using var process=Process.Start(psi)??throw new IOException("Unable to launch service configuration tool.");
            var stdout=process.StandardOutput.ReadToEndAsync();var stderr=process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            output.Text=(await stdout)+Environment.NewLine+(await stderr);
            if(process.ExitCode!=0)MessageBox.Show("Network update failed. See details in the status box.","iSCSI Bridge",MessageBoxButtons.OK,MessageBoxIcon.Error);
        }
        catch(Exception e){output.Text=e.Message;}
        finally{busy=false;binding.Enabled=true;port.Enabled=true;reload.Enabled=true;UpdateControls();}
    }
}
