using System.Diagnostics;
using System.Security.Principal;
using IscsiBridgeWin;

namespace IscsiBridgeWin.Tray;

internal static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if(args.FirstOrDefault()=="--self-test-icon")return Branding.SelfTest();
        ApplicationConfiguration.Initialize();
        if(args.FirstOrDefault()=="--security-edit")
        {
            if(!PrivilegedApply.IsAdmin()){Program.LaunchSecurity();return 0;}
            Application.Run(new SecurityForm());return 0;
        }
        if(args.FirstOrDefault()=="--apply")return PrivilegedApply.RunHelper(args.Skip(1).ToArray());
        if(args.Contains("--manage")||args.Contains("--network"))
        {
            using var mutex=new Mutex(true,args.Contains("--network")?@"Local\IscsiBridgeWinNetworkWindow":@"Local\IscsiBridgeWinMappingManager",out bool first);
            if(!first){MessageBox.Show("This settings window is already open.");return 0;}
            if(args.Contains("--network"))Application.Run(new NetworkForm());
            else Application.Run(new MappingForm());
            return 0;
        }
        using var trayMutex=new Mutex(true,@"Local\IscsiBridgeWinTray",out bool unique);
        if(!unique)return 0;
        Application.Run(new TrayContext());
        return 0;
    }
    internal static void LaunchSecurity()
    {
        try
        {
            var psi=new ProcessStartInfo(Environment.ProcessPath!,"--security-edit"){UseShellExecute=true};
            if(!PrivilegedApply.IsAdmin())psi.Verb="runas";
            Process.Start(psi);
        }
        catch(System.ComponentModel.Win32Exception e)when(e.NativeErrorCode==1223){}
        catch(Exception e){MessageBox.Show(e.Message,"iSCSI-Bridge-Win",MessageBoxButtons.OK,MessageBoxIcon.Error);}
    }
    internal static void LaunchManager(string mode="--manage")
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!,mode){UseShellExecute=true});
        }
        catch(System.ComponentModel.Win32Exception e)when(e.NativeErrorCode==1223){}
        catch(Exception e){MessageBox.Show(e.Message,"iSCSI-Bridge-Win",MessageBoxButtons.OK,MessageBoxIcon.Error);}
    }
}
internal sealed class TrayContext:ApplicationContext
{
    readonly NotifyIcon icon;
    readonly ContextMenuStrip menu=new();
    readonly ToolStripMenuItem status=new("Service status unknown"){Enabled=false};
    readonly System.Windows.Forms.Timer timer=new(){Interval=3000};
    public TrayContext()
    {
        menu.Items.Add(status);
        menu.Items.Add("Manage device mappings…",null,(_,_)=>Program.LaunchManager());
        menu.Items.Add("Network and firewall settings…",null,(_,_)=>Program.LaunchManager("--network"));
        menu.Items.Add("Open Windows iSCSI Initiator",null,(_,_)=>{
            try{Process.Start(new ProcessStartInfo("iscsicpl.exe"){UseShellExecute=true});}
            catch(Exception e){MessageBox.Show(e.Message);}
        });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit tray (service keeps running)",null,(_,_)=>ExitThread());
        icon=new NotifyIcon{Icon=Branding.TrayIcon,Text="iSCSI-Bridge-Win",Visible=true,ContextMenuStrip=menu};
        icon.DoubleClick+=(_,_)=>Program.LaunchManager();
        timer.Tick+=(_,_)=>RefreshStatus();timer.Start();RefreshStatus();
    }
    void RefreshStatus()
    {
        try
        {
            var inv=MappingStore.ReadInventory();
            bool live=inv!=null&&DateTimeOffset.UtcNow-inv.Updated<TimeSpan.FromSeconds(15);
            status.Text=live?$"{inv!.Devices.Count(d=>d.Enabled)} mapped / {inv.Devices.Count(d=>d.Reserved)} reserved":"Service inventory unavailable";
            icon.Text="iSCSI-Bridge-Win: "+status.Text;
        }
        catch{status.Text="Service inventory unavailable";icon.Text="iSCSI-Bridge-Win";}
    }
    protected override void ExitThreadCore(){timer.Stop();timer.Dispose();icon.Visible=false;icon.Dispose();menu.Dispose();base.ExitThreadCore();}
}
internal sealed class MappingForm:Form
{
    readonly ListView list=new(){Dock=DockStyle.Fill,View=View.Details,CheckBoxes=true,FullRowSelect=true,HideSelection=false,ShowItemToolTips=true};
    readonly Label info=new(){Dock=DockStyle.Fill,AutoSize=false,Padding=new Padding(8),TextAlign=ContentAlignment.MiddleLeft};
    readonly Button apply=new(){Text="Apply mappings",AutoSize=true,Enabled=false};
    readonly Button refresh=new(){Text="Refresh / discard edits",AutoSize=true};
    readonly System.Windows.Forms.Timer timer=new(){Interval=3000};
    bool loading,dirty,live,busy;
    string[]? loadedSelection;
    public MappingForm()
    {
        Icon=Branding.WindowIcon;
        Text="iSCSI-Bridge-Win — physical device mappings";
        MinimumSize=new Size(760,420);Size=new Size(1050,550);StartPosition=FormStartPosition.CenterScreen;
        list.Columns.Add("Export",70);list.Columns.Add("Device",260);list.Columns.Add("Type",85);list.Columns.Add("Status",225);list.Columns.Add("Target IQN",350);
        var header=new Label{Dock=DockStyle.Fill,Text="Checked devices are offered to iSCSI initiators. Only connected devices hold a native reservation. Uncheck to stop exporting and release the reservation.",Padding=new Padding(8),AutoSize=false};
        var buttons=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.RightToLeft,Padding=new Padding(6)};
        buttons.Controls.Add(apply);buttons.Controls.Add(refresh);
        var table=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=4};
        table.RowStyles.Add(new RowStyle(SizeType.Absolute,56));table.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        table.RowStyles.Add(new RowStyle(SizeType.Absolute,56));table.RowStyles.Add(new RowStyle(SizeType.Absolute,48));
        table.Controls.Add(header,0,0);table.Controls.Add(list,0,1);table.Controls.Add(info,0,2);table.Controls.Add(buttons,0,3);
        Controls.Add(table);
        list.ItemCheck+=(_,e)=>{
            if(loading)return;
            var row=(MappingRow)list.Items[e.Index].Tag!;
            // An ineligible/missing device may be unchecked, but cannot be newly selected.
            if(e.NewValue==CheckState.Checked&&!row.Eligible&&!row.Enabled){e.NewValue=e.CurrentValue;return;}
            dirty=true;apply.Enabled=live;
        };
        refresh.Click+=(_,_)=>{if(!dirty||MessageBox.Show("Discard unapplied edits?","iSCSI-Bridge-Win",MessageBoxButtons.YesNo)==DialogResult.Yes){dirty=false;LoadRows();}};
        apply.Click+=async(_,_)=>await Apply();
        timer.Tick+=(_,_)=>{if(busy)return;if(!dirty)LoadRows();else UpdateLive();};timer.Start();
        FormClosed+=(_,_)=>timer.Dispose();
        FormClosing+=(_,e)=>{if(busy){e.Cancel=true;return;}if(dirty&&MessageBox.Show("Discard unapplied edits?","iSCSI-Bridge-Win",MessageBoxButtons.YesNo)!=DialogResult.Yes)e.Cancel=true;};
        LoadRows();
    }
    void UpdateLive()
    {
        try{var inv=MappingStore.ReadInventory();live=inv!=null&&DateTimeOffset.UtcNow-inv.Updated<TimeSpan.FromSeconds(15);}
        catch{live=false;}
        apply.Enabled=dirty&&live;
        if(!live)info.Text="Service inventory unavailable or stale. Start the service and refresh before applying.";
    }
    void LoadRows()
    {
        loading=true;list.BeginUpdate();
        try
        {
            var inv=MappingStore.ReadInventory();loadedSelection=MappingStore.ReadSelection();
            live=inv!=null&&DateTimeOffset.UtcNow-inv.Updated<TimeSpan.FromSeconds(15);
            list.Items.Clear();
            var rows=(inv?.Devices??[]).ToList();
            foreach(var name in loadedSelection??[])
                if(!rows.Any(r=>r.Name.Equals(name,StringComparison.OrdinalIgnoreCase)))
                    rows.Add(new(name,"Unknown",name,"",false,true,false,"Not currently detected"));
            foreach(var row in rows.OrderBy(r=>r.Kind).ThenBy(r=>r.Description))
            {
                bool enabled=loadedSelection==null?row.Enabled:loadedSelection.Contains(row.Name,StringComparer.OrdinalIgnoreCase);
                var item=new ListViewItem(""){Tag=row with{Enabled=enabled},Checked=enabled};
                item.SubItems.Add(row.Description);item.SubItems.Add(row.Kind);
                item.SubItems.Add(row.Reserved?(enabled?"Reserved / connecting":"Releasing reservation"):
                    !row.Eligible?row.Reason:enabled?"Mapped, not reserved":"Local / not exported");
                item.SubItems.Add(row.Name);item.ToolTipText=row.Path;
                list.Items.Add(item);
            }
            info.Text=!live?"Service inventory unavailable or stale. Start the service and refresh before applying.":
                loadedSelection==null?"Legacy automatic export is active. Apply to save an explicit selection; newly discovered devices will then be disabled by default.":
                "Selection is saved machine-wide in the registry. A connected device is released only after outstanding physical I/O finishes.";
        }
        catch(Exception e){live=false;info.Text=e.Message;}
        finally{list.EndUpdate();loading=false;apply.Enabled=dirty&&live;}
        // Allow committing the initial explicit selection without toggling a checkbox.
        if(live&&loadedSelection==null)apply.Enabled=true;
    }
    async Task Apply()
    {
        try
        {
            UpdateLive();if(!live)return;
            var current=MappingStore.ReadSelection();
            if((current==null)!=(loadedSelection==null)||!(current??[]).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(loadedSelection??[]))
                throw new IOException("Mappings changed in another process. Refresh before applying.");
            var selected=list.CheckedItems.Cast<ListViewItem>().Select(i=>((MappingRow)i.Tag!).Name).ToArray();
            var inv=MappingStore.ReadInventory();
            var removed=(inv?.Devices??[]).Where(r=>r.Reserved&&!selected.Contains(r.Name,StringComparer.OrdinalIgnoreCase)).ToArray();
            var disabled=list.Items.Cast<ListViewItem>().Where(i=>!i.Checked&&((MappingRow)i.Tag!).Enabled).ToArray();
            if((removed.Length>0||disabled.Length>0)&&MessageBox.Show("Removing exports can disconnect an active or newly connected iSCSI session. Currently reported reserved devices:\n\n"+
                (removed.Length==0?"(none)":string.Join("\n",removed.Select(r=>r.Description)))+
                "\n\nUnmount filesystems and disconnect clients before removing mappings. Force removal can interrupt I/O and cause data loss. Continue?",
                "Disconnect selected targets?",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            busy=true;list.Enabled=false;refresh.Enabled=false;apply.Enabled=false;
            if(await PrivilegedApply.Invoke(new[]{"--apply-mappings",MappingStore.SelectionToken(loadedSelection)}.Concat(selected)))
            {dirty=false;LoadRows();}
            else info.Text="Changes were not applied; your edits are retained.";

        }
        catch(Exception e){MessageBox.Show(e.Message,"Unable to apply mappings",MessageBoxButtons.OK,MessageBoxIcon.Error);}
        finally{busy=false;list.Enabled=true;refresh.Enabled=true;apply.Enabled=live&&(dirty||loadedSelection==null);}
    }
}
