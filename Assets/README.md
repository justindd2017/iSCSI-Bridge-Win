# Windows branding

The authoritative artwork is [iSCSI-Bridge-Win.svg](iSCSI-Bridge-Win.svg), supplied by the project owner. The path, line and rectangle coordinates, stroke width, caps, joins and viewBox are unchanged. The SVG namespace is corrected to the standard W3C namespace. A fixed blue color (#2679B8) resolves currentColor for consistent rendering on light and dark backgrounds.

The documentation PNG is 256 × 256 pixels with transparency. The ICO contains nine 32-bit BGRA entries (16, 20, 24, 32, 40, 48, 64, 128 and 256 pixels) with alpha and AND masks. Each resolution was rasterized directly from the SVG at four times its target resolution and box-filtered for antialiasing; the largest size is no longer an enlargement of a smaller bitmap.

Both executable projects reference this ICO via ApplicationIcon. The tray also embeds it as a managed resource (IscsiBridgeWin.Tray.Brand.ico), so the notification-area icon and settings windows never depend on an external file. Inno Setup references the same ICO and the installed-app entry uses the service executable's icon. The PowerShell management shortcut explicitly uses the service executable's icon.

## Regenerate artwork (optional)

With Python, CairoSVG and Pillow installed, run python Assets/Generate-Icons.py from the repository root. CairoSVG also requires the native Cairo library. This is an asset-maintenance step, not a build dependency: the rendered files are committed. The PNG's encoding can vary across Pillow versions without changing the pixels. The script is intended for this single-color SVG.

Run Local-Build.ps1 afterward. The build checks decoding and transparency of the embedded tray icon at 16, 32 and 48 pixels before compiling the installer.
