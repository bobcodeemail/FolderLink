# Folder Linker (`mklink` GUI)

A modern dark-mode Windows desktop utility (WPF / .NET 10) for relocating folders and creating Windows `mklink` Directory Junctions (`/J`) or Directory Symbolic Links (`/D`).

## Features

- **Move & Link (Default Mode)**: Safely moves a source folder's contents to a destination folder (same-drive instant move or cross-drive copy with progress bar, free-space check, and cancel support) and creates a `mklink` junction/symlink at the original source path.
- **Link Only Mode**: Creates a link inside a destination folder pointing to an existing source folder without moving any files.
- **Directory Junction (`/J`) & Symbolic Link (`/D`)**: Supports `/J` for local drives without Administrator privileges, plus `/D` with one-click UAC elevation (**Move & Link as Admin**).
- **Dark Mode UI**: Native Windows dark title bar (DWM immersive dark mode), dark option cards, slim dark scrollbars, and drag-and-drop folder inputs.
- **Live Command Preview & Validation**: Displays the exact `mklink` command before execution and prevents overwriting existing paths or creating circular links.
- **Safe Unlink**: Removes only reparse points (junctions/symlinks) without deleting files in the target folder.

## Build & Run

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/) on Windows.

```powershell
dotnet build -c Release
.\bin\Release\net10.0-windows\MklinkGui.exe
```
