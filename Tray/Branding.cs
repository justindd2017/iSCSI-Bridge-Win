using System.Drawing;

namespace IscsiBridgeWin.Tray;

// The same multi-resolution artwork is embedded in the executable and the managed
// resources. No loose files, installation path, administrator privileges or network
// access are needed to display it.
internal static class Branding
{
    const string ResourceName="IscsiBridgeWin.Tray.Brand.ico";

    // WinForms uses these shared icons for the lifetime of this process.
    static readonly Lazy<Icon> small=new(()=>Load(SystemInformation.SmallIconSize));
    static readonly Lazy<Icon> window=new(()=>Load(SystemInformation.IconSize));
    internal static Icon TrayIcon=>small.Value;
    internal static Icon WindowIcon=>window.Value;

    static Icon Load(Size size)
    {
        using var stream=typeof(Branding).Assembly.GetManifestResourceStream(ResourceName)
            ??throw new InvalidOperationException("Embedded iSCSI-Bridge-Win icon is missing.");
        using var source=new Icon(stream,size);
        return (Icon)source.Clone();
    }

    // Run on the build host without opening any windows or touching service settings.
    internal static int SelfTest()
    {
        try
        {
            foreach(int size in new[]{16,32,48})
            {
                using var icon=Load(new Size(size,size));
                if(icon.Width!=size||icon.Height!=size)return 1;
                using var bitmap=icon.ToBitmap();
                if(bitmap.Width!=size||bitmap.Height!=size)return 1;
                // The replacement SVG is outline artwork with transparent interiors.
                // Do not require any particular interior pixel to be opaque.
                if(bitmap.GetPixel(0,0).A!=0||bitmap.GetPixel(size-1,0).A!=0||
                   bitmap.GetPixel(0,size-1).A!=0||bitmap.GetPixel(size-1,size-1).A!=0)return 1;
                int visible=0,transparent=0;
                for(int y=0;y<size;y++)
                    for(int x=0;x<size;x++)
                    {
                        byte alpha=bitmap.GetPixel(x,y).A;
                        if(alpha>0)visible++;else transparent++;
                    }
                if(visible<size*size/20||transparent<size*size/20)return 1;
            }
            return 0;
        }
        catch{return 1;}
    }
}
