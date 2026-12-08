# VR Monitor

A tiny Windows dashboard for testing PC VR (Unity + Meta Quest Link) on a laptop.

It answers the question *"why is it lagging right now?"* at a glance: is the laptop holding the graphics card back, is graphics memory full, is the Link cable slow, or is the laptop too hot?

![VR Monitor](docs/screenshot.png)

## What it shows

Values are colour-coded: **green** = fine, **yellow** = keep an eye on it, **red** = likely causing lag.

| Section | Details |
|---|---|
| **Power** | Windows power plan and power mode. Warns when the laptop isn't in *Best performance*. |
| **Graphics card** | Temperature, load, clock and performance state, power draw vs. allowed limit, **whether it is being throttled and why** (heat or power), and VRAM use. |
| **Unity Editor** | Unity's RAM, its graphics-card memory, and how much has **spilled into system RAM**. A large spill means VRAM is full and frames will stall. |
| **Laptop** | CPU load, RAM, and board temperature. |
| **Quest Link** | Cable speed (USB 2 / USB 3) and the share of frames lost on the way to the headset, read from Meta's Link logs. Updated about once a minute. |

## Controls

- **Best performance / Balanced**: switch the Windows power mode with one click.
- **Keep Best performance**: some laptops (and OEM power tools) quietly switch the power plan back. With this ticked, Best performance is re-applied within a few seconds whenever it changes.
- **Headset FPS HUD**: toggles Meta's Performance HUD inside the headset. It shows the real frame rate the headset receives, dropped frames, and performance headroom. Uses Meta's own `OculusDebugToolCLI`.
- **Always on top**: keeps the window above the Unity Editor.

Settings are saved next to the exe in `VRMonitor.settings`.

## Lightweight by design

- Reads the GPU through NVIDIA's NVML library and Windows performance counters once per second. Slower checks run every 3–15 seconds.
- Reads only the tail of Meta's log files.
- No background services and no installs. About 0.01% CPU on a modern laptop.

## Requirements

- Windows 10/11 with .NET Framework 4.x (preinstalled on Windows).
- An NVIDIA GPU for the graphics-card section (`nvml.dll` ships with the NVIDIA driver).
- Meta Quest Link / Meta Horizon Link app for the Link section and the headset HUD.

Anything that's missing just shows as "not available". The rest of the dashboard still works.

## Build

No SDK needed. Windows already includes the C# compiler:

```bat
build.bat
```

This produces `VRMonitor.exe` in the same folder. To pin it, run it, right-click its taskbar icon and choose **Pin to taskbar**.

## Notes

- Power-mode switching uses the documented Windows power plans: *Balanced* plus the *Best performance* power-mode overlay. Nothing else on the system is changed.
- The Unity section looks for a process named `Unity`. The other sections work without Unity running.
