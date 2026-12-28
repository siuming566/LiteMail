# LiteMail 0.6.0

## Custom themes

Open **Settings → Appearance** to import a CSS file or a theme ZIP. Import the ZIP directly, with no extraction. Use the top-right theme button to cycle through Light, Dark, and your imported themes. LiteMail remembers your selection locally.

[Minions ZIP](https://github.com/siuming566/LiteMail/releases/download/v0.6.0/Minions.zip) · [Frozen ZIP](https://github.com/siuming566/LiteMail/releases/download/v0.6.0/Frozen.zip) · [Demon Slayer ZIP](https://github.com/siuming566/LiteMail/releases/download/v0.6.0/Demon-Slayer.zip) · [Midgar ZIP](https://github.com/siuming566/LiteMail/releases/download/v0.6.0/Midgar.zip)

Download the Windows application separately from the theme ZIPs. The [theme gallery](https://github.com/siuming566/LiteMail/blob/v0.6.0/README.md#custom-themes) shows all four samples.

## Creating and managing themes

- Download a Light or Dark CSS template from Appearance. Set only the properties you want to override.
- For bundled images and fonts, place `theme.css` at the ZIP root. Use relative paths. The compressed and unpacked size limits are each 12 MiB.
- Re-import the same filename to update a theme. Removing the active custom theme returns to its Light or Dark base.
- The Windows app now restores light backgrounds correctly when switching from a dark startup.

## Upgrading

Exit LiteMail from the tray, back up your data directory, and replace the application folder with the extracted Windows build. Keep the data directory beside the application folder. The portable Windows x64 build requires WebView2 and is unsigned.
