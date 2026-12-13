using System.Diagnostics;
using System.Text.Json;
using IscsiBridgeWin;

namespace IscsiBridgeWin.Tray;
internal sealed class SecurityForm:Form
{
    readonly ComboBox chap=new(){DropDownStyle=ComboBoxStyle.DropDownList,Dock=DockStyle.Fill};
    readonly TextBox name=new(){Dock=DockStyle.Fill},secret=new(){Dock=DockStyle.Fill,UseSystemPasswordChar=true};
    readonly TextBox reverseName=new(){Dock=DockStyle.Fill},reverseSecret=new(){Dock=DockStyle.Fill,UseSystemPasswordChar=true};
    readonly CheckBox discovery=new(){Text="Require CHAP during discovery too",AutoSize=true};
    readonly ComboBox ipsec=new(){DropDownStyle=ComboBoxStyle.DropDownList,Dock=DockStyle.Fill};
    readonly TextBox key=new(){Dock=DockStyle.Fill,UseSystemPasswordChar=true};
    readonly Button save=new(){Text="Apply security settings",AutoSize=true};
    readonly Label status=new(){Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft};
    string revision="";
    bool busy;
    public SecurityForm()
    {
        Icon=Branding.WindowIcon;
        Text="iSCSI-Bridge-Win — CHAP and IPsec (administrator)";
        Size=new Size(760,590);MinimumSize=new Size(650,520);StartPosition=FormStartPosition.CenterScreen;
        chap.Items.AddRange(new object[]{"None","OneWay","Mutual"});
        ipsec.Items.AddRange(new object[]{"Off","Psk","SystemPolicy"});
        var panel=new TableLayoutPanel{Dock=DockStyle.Fill,Padding=new Padding(12),ColumnCount=2,RowCount=11};
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,190));panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        for(int i=0;i<11;i++)panel.RowStyles.Add(new RowStyle(i==8||i==9?SizeType.Percent:SizeType.Absolute,i==8?60:i==9?40:36));
        void Field(string text,Control control,int row){panel.Controls.Add(new Label{Text=text,Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft},0,row);panel.Controls.Add(control,1,row);}
        Field("CHAP mode",chap,0);Field("Initiator CHAP name",name,1);Field("Initiator CHAP secret",secret,2);
        Field("Reverse CHAP name",reverseName,3);Field("Reverse CHAP secret",reverseSecret,4);
        panel.Controls.Add(discovery,1,5);Field("IPsec encryption",ipsec,6);Field("IKEv1 pre-shared key",key,7);
        var hint=new Label{Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft,Text="CHAP authenticates but does not encrypt. Use different 12–15 character ASCII forward/reverse secrets. Psk requires matching Windows initiator IPsec key; SystemPolicy uses Windows machine authentication policy. IPsec requires encrypted ESP transport. Local loopback is not an encrypted network path. Changing settings restarts the service."};
        panel.Controls.Add(hint,0,8);panel.SetColumnSpan(hint,2);
        panel.Controls.Add(status,0,9);panel.SetColumnSpan(status,2);
        panel.Controls.Add(save,1,10);Controls.Add(panel);
        chap.SelectedIndexChanged+=(_,_)=>RefreshControls();ipsec.SelectedIndexChanged+=(_,_)=>RefreshControls();
        save.Click+=async(_,_)=>await Save();FormClosing+=(_,e)=>{if(busy)e.Cancel=true;};
        try
        {
            var c=Config.Load(validateNetwork:false).Security;revision=c.Revision();
            chap.SelectedItem=c.ChapMode;name.Text=c.ChapName;secret.Text=c.ChapSecret;reverseName.Text=c.MutualName;reverseSecret.Text=c.MutualSecret;
            discovery.Checked=c.AuthenticateDiscovery;ipsec.SelectedItem=c.IpsecMode;key.Text=c.IpsecKey;
            status.Text="Secrets are DPAPI-protected in the administrator/SYSTEM-only service configuration.";
        }
        catch(Exception ex){status.Text=ex.Message;}
        RefreshControls();
    }
    void RefreshControls()
    {
        bool enabled=!busy&&chap.SelectedItem is string mode&&mode!="None";
        chap.Enabled=!busy;ipsec.Enabled=!busy;name.Enabled=secret.Enabled=discovery.Enabled=enabled;
        reverseName.Enabled=reverseSecret.Enabled=enabled&&(string?)chap.SelectedItem=="Mutual";
        key.Enabled=!busy&&(string?)ipsec.SelectedItem=="Psk";
        save.Enabled=!busy&&revision.Length!=0;
    }
    async Task Save()
    {
        try
        {
            var opt=new SecurityOptions{ChapMode=(string?)chap.SelectedItem??"None",AuthenticateDiscovery=discovery.Enabled&&discovery.Checked,
                ChapName=name.Enabled?name.Text:"",ChapSecret=secret.Enabled?secret.Text:"",
                MutualName=reverseName.Enabled?reverseName.Text:"",MutualSecret=reverseSecret.Enabled?reverseSecret.Text:"",
                IpsecMode=(string?)ipsec.SelectedItem??"Off",IpsecKey=key.Enabled?key.Text:""};
            opt.Validate();
            if(MessageBox.Show("Unmount all filesystems and disconnect initiators before applying security changes. Continue?","iSCSI-Bridge-Win",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            busy=true;RefreshControls();status.Text="Applying security policy...";
            var psi=new ProcessStartInfo(PrivilegedApply.ServiceExe,"--configure-security-stdin"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};
            using var proc=Process.Start(psi)??throw new IOException("Cannot launch security helper.");
            var stdout=proc.StandardOutput.ReadToEndAsync();var stderr=proc.StandardError.ReadToEndAsync();
            await proc.StandardInput.WriteAsync(JsonSerializer.Serialize(new SecurityUpdate(revision,opt)));proc.StandardInput.Close();
            await proc.WaitForExitAsync();
            status.Text=(await stdout)+Environment.NewLine+(await stderr);
            if(proc.ExitCode==0){revision=opt.Revision();MessageBox.Show("Security settings applied.","iSCSI-Bridge-Win");CloseAfterSave();}
        }
        catch(Exception ex){status.Text=ex.Message;}
        finally{busy=false;RefreshControls();}
    }
    void CloseAfterSave(){busy=false;Close();}
}
