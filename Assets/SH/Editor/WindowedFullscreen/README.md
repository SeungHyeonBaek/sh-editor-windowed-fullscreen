# SH Editor Windowed Fullscreen

An editor utility asset that turns the Unity Editor main window into Windows-style windowed fullscreen.

## Features

- Toggle fullscreen with `F11` or the menu
- Exit fullscreen with `Esc`
- Automatically return to windowed mode when another application comes to the front
- Re-apply fullscreen when the Unity Editor becomes foreground again

## Menu

- `Tools/Windowed Fullscreen/Toggle`
- `Tools/Windowed Fullscreen/Exit`

## Limitations

- Windows Editor only
- Uses internal Unity APIs and Win32 calls, so future Unity versions may require adjustments
