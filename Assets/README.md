# Windows branding

The generated tape/bridge/network illustration is included as a reduced 128 × 128 PNG for documentation. The Windows ICO is derived from that illustration, with transparent outer corners and nine 32-bit BGRA icon entries (16, 20, 24, 32, 40, 48, 64, 128 and 256 pixels). The 256-pixel entry is enlarged from the 128-pixel artwork.

Both executable projects reference this ICO via ApplicationIcon. The tray also embeds it as a managed resource (IscsiBridgeWin.Tray.Brand.ico), so the notification-area icon and settings windows never depend on an external file. Inno Setup references the same ICO and the installed-app entry uses the service executable's icon. The PowerShell management shortcut explicitly uses the service executable's icon.

To replace the artwork, update both image files together, preserve the icon sizes and transparent corners, and run Local-Build.ps1. The build checks the embedded icon at 16, 32 and 48 pixels before compiling the installer. No image conversion tool is required to build the project.
