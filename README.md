# Servitor

Servitor installs and removes SPT mods from ZIP and 7z archives. You can review the files it will copy, overwrite or remove before applying changes.

## Runtime requirements

- Windows 10 version 1809 (build 17763) or later, on x64.
- [7-Zip for Windows](https://www.7-zip.org/download.html), even for ZIP files. Servitor looks for `7z.exe` in the registered installation folder or the standard Program Files locations.
- A writable SPT folder containing `EscapeFromTarkov.exe` and `BepInEx`. Servitor rejects linked paths, including junctions.

## Getting started

1. Extract `Servitor.exe` from the release ZIP into your SPT folder and run it. If you keep it elsewhere, click **SPT folder** to select the installation.
2. In **Archives**, drop a mod archive onto the window. Servitor stores a copy in `Servitor\archives` under that installation.
3. Select the archive and click **Install**. Review the selected files before confirming. If `SPT_Runtime\SPT.Server.exe` is absent, Servitor leaves server mods unchecked by default.

To remove installed files, select the archive and click **Uninstall**. **Delete** removes only the stored archive.

Reviews started from **Archives** return there when you finish, cancel or skip the last archive. If you start in **Install** or **Uninstall**, Servitor stays on that tab so you can review another archive.
