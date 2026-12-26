# Servitor

Servitor manages mod archives for SPT. It scans your installation and archive library on demand to see which files are installed.

## Requirements

- Windows 10 version 1809 (build 17763) or later, on x64.
- [7-Zip for Windows](https://www.7-zip.org/download.html), even for ZIP files. Servitor looks for `7z.exe` in the registered installation folder or the standard Program Files locations.

## Getting started

1. Extract `Servitor.exe` from the release ZIP into your SPT folder and run it. If you keep it elsewhere, click **SPT folder** to select the installation.
2. In **Archives**, drop a mod archive onto the window. Servitor stores a copy in `Servitor\archives` under that installation.
3. Select the archive and click **Install**. Review the selected files before confirming.

To remove installed files, select the archive and click **Uninstall**. **Delete** removes only the stored archive.

## Screenshots

### Main view

![](https://assets.liquidwarp.net/spt/servitor-01-archive-audit.jpg)

### Incomplete install

![](https://assets.liquidwarp.net/spt/servitor-02-repair-missing-file.jpg)

### Detected update

![](https://assets.liquidwarp.net/spt/servitor-03-infil-update.jpg)

### Uninstall

![](https://assets.liquidwarp.net/spt/servitor-05-uninstall-and-keep-config.jpg)
