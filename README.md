# Tap2x

A small Windows auto-clicker that watches the Roblox window for the purple "2x tap power" button and clicks it when it appears.

## Use

- Run `Tap2x.exe`. A small status window opens.
- Press `\` (or the window's button) to toggle it on and off.
- Closing the window exits.

It only scans while Roblox is the foreground window, and tells the button (purple disk with a white or yellow hand) apart from the character's purple glow.

## Build

No installs needed; uses the C# compiler that ships with .NET Framework:

```
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe -nologo -optimize -target:winexe -win32icon:Tap2x.ico -r:System.Drawing.dll -r:System.Windows.Forms.dll Tap2x.cs
```

## Diagnostics

Build a console version (`-target:exe -out:test.exe`), then:

- `test.exe --test screenshot.png` runs detection on a saved screenshot.
- `test.exe --watch N outDir` watches the Roblox window for N seconds and saves frames.

At runtime it writes `tap2x.log` and saves snapshots to `snapshots/` next to the exe.
