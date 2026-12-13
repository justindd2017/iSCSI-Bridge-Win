using System.Diagnostics;
using System.Net;
using IscsiBridgeWin;

namespace IscsiBridgeWin.Tray;
internal sealed class NetworkForm:Form
{
    sealed record Choice(IPAddress Address,string Label){public override string ToString()=>Label;}
    readonly CheckedListBox binding=new(){CheckOnClick=true,Dock=DockStyle.Fill,HorizontalScrollbar=true};
    readonly CheckBox allInterfaces=new(){Text="All interfaces (IPv4 and IPv6, including future addresses)",AutoSize=true};
    readonly NumericUpDown port=new(){Minimum=1,Maximum=65535,Value=3260,Dock=DockStyle.Fill};
    readonly CheckBox anyClient=new(){Text="Allow any initiator IP (trusted isolated networks only)",AutoSize=true};
    readonly TextBox clients=new(){Multiline=true,ScrollBars=ScrollBars.Vertical,Dock=DockStyle.Fill};
    readonly CheckBox publicNetwork=new(){Text="Also allow configured initiators on Public network profiles",AutoSize=true};
    readonly TextBox output=new(){ReadOnly=true,Multiline=true,ScrollBars=ScrollBars.Vertical,Dock=DockStyle.Fill};
    readonly Button apply=new(){Text="Apply network settings",AutoSize=true};
    readonly Button reload=new(){Text="Refresh interfaces / settings",AutoSize=true};
    readonly Button security=new(){Text="Edit CHAP / IPsec…",AutoSize=true};
    bool busy,loading;
    NetworkView? loadedView;
    public NetworkForm()
    {
        Icon=Branding.WindowIcon;
        Text="iSCSI-Bridge-Win — Network and firewall";
        MinimumSize=new Size(740,590);Size=new Size(880,720);StartPosition=FormStartPosition.CenterScreen;
        var panel=new TableLayoutPanel{Dock=DockStyle.Fill,Padding=new Padding(12),ColumnCount=2,RowCount=9};
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,165));panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        foreach(var size in new[]{28,0,34,28,0,28,64,0,40})
            panel.RowStyles.Add(new RowStyle(size==0?SizeType.Percent:SizeType.Absolute,size==0?33.333f:size));
        void LabelAt(string text,int row)=>panel.Controls.Add(new Label{Text=text,Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft},0,row);
        panel.Controls.Add(allInterfaces,1,0);
        LabelAt("Bind interface / IP\n(check one or more)",1);panel.Controls.Add(binding,1,1);
        LabelAt("TCP port",2);panel.Controls.Add(port,1,2);
        panel.Controls.Add(anyClient,1,3);
        LabelAt("Authorized initiators\nIP or CIDR/netmask\n(one per line)",4);panel.Controls.Add(clients,1,4);
        panel.Controls.Add(publicNetwork,1,5);
        var hint=new Label{Text="Examples: 192.168.1.20, 192.168.1.0/24, 192.168.1.0/255.255.255.0, fd00:1234::/64. Empty list denies remote clients. No CHAP/encryption. Applying restarts the service; unmount and disconnect first.",Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft};
        panel.Controls.Add(hint,0,6);panel.SetColumnSpan(hint,2);
        panel.Controls.Add(output,0,7);panel.SetColumnSpan(output,2);
        var buttons=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.RightToLeft};buttons.Controls.Add(apply);buttons.Controls.Add(reload);buttons.Controls.Add(security);panel.Controls.Add(buttons,0,8);panel.SetColumnSpan(buttons,2);
        Controls.Add(panel);
        reload.Click+=(_,_)=>LoadSettings();
        security.Click+=(_,_)=>Program.LaunchSecurity();
        apply.Click+=async(_,_)=>await Apply();
        binding.ItemCheck+=(_,_)=>{if(!loading&&IsHandleCreated)BeginInvoke((Action)UpdateControls);};
        allInterfaces.CheckedChanged+=(_,_)=>UpdateControls();
        anyClient.CheckedChanged+=(_,_)=>UpdateControls();
        FormClosing+=(_,e)=>{if(busy)e.Cancel=true;};
        LoadSettings();
    }
    Choice[] Selected()=>binding.CheckedItems.Cast<Choice>().ToArray();
    void UpdateControls()
    {
        if(loading)return;
        bool remote=allInterfaces.Checked||Selected().Any(c=>!IPAddress.IsLoopback(c.Address));
        allInterfaces.Enabled=!busy;binding.Enabled=!busy&&!allInterfaces.Checked;
        anyClient.Enabled=remote&&!busy;clients.Enabled=remote&&!busy&&!anyClient.Checked;publicNetwork.Enabled=remote&&!busy;
        security.Enabled=!busy;
        apply.Enabled=!busy&&loadedView!=null&&(allInterfaces.Checked||Selected().Length>0);
    }
    void LoadSettings()
    {
        loading=true;loadedView=null;
        try
        {
            var c=MappingStore.ReadNetwork()??throw new IOException("Configuration view unavailable. Start or reinstall the service.");
            loadedView=c;
            binding.Items.Clear();
            var selected=new List<IPAddress>();
            bool invalid=false;
            foreach(var raw in c.BindAddresses??[c.BindAddress])
                try{selected.Add(NetworkPolicy.Parse(raw));}catch(ArgumentException){invalid=true;}
            foreach(var i in NetworkPolicy.Interfaces())binding.Items.Add(new Choice(i.Address,i.Label),selected.Contains(i.Address));
            foreach(var ip in selected.Where(a=>!binding.Items.Cast<Choice>().Any(i=>i.Address.Equals(a))))
                binding.Items.Add(new Choice(ip,$"{ip} (currently unavailable)"),true);
            allInterfaces.Checked=c.BindAllInterfaces;
            anyClient.Checked=c.AllowAnyClient;
            port.Value=Math.Clamp(c.Port,1,65535);
            clients.Text=string.Join(Environment.NewLine,c.AllowedClients??[]);
            publicNetwork.Checked=c.AllowPublicNetwork;
            output.Text=invalid&&!allInterfaces.Checked?"Legacy or invalid bind detected. Choose explicit addresses or All interfaces.":
                "Saved settings loaded. Check the desired interface addresses; All interfaces includes future adapter/IP changes.";
            output.AppendText(Environment.NewLine+$"CHAP: {c.ChapMode}; discovery CHAP: {c.AuthenticateDiscovery}; IPsec: {c.IpsecMode}. Use Edit CHAP / IPsec to change security.");
        }
        catch(Exception e){output.Text=e.Message;}
        finally{loading=false;UpdateControls();}
    }
    async Task Apply()
    {
        try
        {
            var selected=Selected().Select(c=>c.Address.ToString()).ToArray();
            bool remote=allInterfaces.Checked||Selected().Any(c=>!IPAddress.IsLoopback(c.Address));
            string[] addresses=remote&&!anyClient.Checked?clients.Text.Split(new[]{' ', ',', ';','\r','\n','\t'},StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries):[];
            var proposed=new Config{BindAddresses=selected,BindAllInterfaces=allInterfaces.Checked,Port=(int)port.Value,AllowedClients=addresses,AllowAnyClient=remote&&anyClient.Checked,AllowPublicNetwork=remote&&publicNetwork.Checked};
            NetworkPolicy.Validate(proposed);
            bool wide=proposed.AllowAnyClient||proposed.AllowedClients.Any(a=>NetworkPolicy.ParseClient(a).Prefix==0);
            string warning=wide?"\n\nWARNING: This authorizes all addresses in at least one IP family. Verify CHAP and IPsec security settings; use only a trusted isolated storage network.":"";
            if(MessageBox.Show("Applying network settings starts or restarts the service and disconnects any iSCSI clients. Confirm that all filesystems are unmounted and clients disconnected."+warning,"Apply network configuration",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            busy=true;port.Enabled=false;reload.Enabled=false;UpdateControls();
            output.Text="Applying network settings and firewall; waiting for the service to drain...";
            var scopes=proposed.AllowAnyClient?new[]{"*"}:addresses;
            if(await PrivilegedApply.Invoke(new[]{"--configure-network-if",loadedView!.Token(),proposed.BindAllInterfaces?"*":string.Join(",",selected),proposed.Port.ToString(),proposed.AllowPublicNetwork?"all":"private"}.Concat(scopes)))
            {LoadSettings();output.Text="Network settings saved. Service started or restarted.";}
            else output.Text="Changes were not applied; your edits are retained.";
        }
        catch(Exception e){output.Text=e.Message;}
        finally{busy=false;port.Enabled=true;reload.Enabled=true;UpdateControls();}
    }
}
