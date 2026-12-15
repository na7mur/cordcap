# CordCap

**CordCap keeps the Discord desktop app light on Windows.** It caps Discord's CPU use, frees its memory while you're not using it, gets out of the way of full-screen games, and switches Discord between your GPUs with one click. It never touches Discord's files: no mods, no injection. Everything goes through standard Windows and driver settings, applied from outside the app.

> CordCap is an independent project. It is not made, endorsed or supported by Discord Inc.

## Download

Get the latest **CordCap.zip** from [Releases](../../releases/latest). Unzip it and double-click `CordCap.exe`, then click **Yes**. No admin rights needed.

Windows may say "Windows protected your PC", because the app isn't code-signed. Click **More info**, then **Run anyway**.

## What it does

| | |
|---|---|
| **CPU cap** | Discord runs inside a Windows Job Object with a hard CPU cap: 10% of your CPU while you use it, 5% while it's quiet in the background. You can change both in the window. |
| **Smart switching** | The higher cap kicks in instantly when Discord comes to the front, when the mouse is over it, during voice calls, and while it plays sound or video. |
| **Cores** | Discord is kept on two of your CPU's cores (the last two), so it can't spread over all of them. CPUs with fewer than 6 cores keep all of them. |
| **Memory** | After 90 seconds of quiet, it frees Discord's memory and marks it low priority, so games get RAM first. |
| **Game mode** | While a full-screen game is in front and Discord is quiet, the part that draws Discord's window drops to below-normal priority. Its sound, video and graphics processes are left alone, and nothing changes while you're in a call. |
| **GPU switch** | One click (in the window, from the tray, or with the desktop shortcut) moves Discord between your integrated and dedicated GPU. CordCap checks that the switch worked, and if Discord needs a restart to finish, it waits until you're out of a call. |
| **Per-program GPU** | Discord's interface goes on the GPU you pick. Its voice and video engine prefers the dedicated GPU, for better encoding. |
| **NVIDIA** | Gives Discord "Normal" power in its NVIDIA driver profile, and a 60 fps cap while it draws on the NVIDIA card. |
| **Discord updates** | It works with the current Discord client and its upcoming new one, and survives Discord updates. |
| **Never mid-call** | It never restarts Discord while you're in a voice call. |

CordCap itself uses about 0.1% CPU.

## Remove

Go to **Settings › Apps › CordCap › Uninstall**, or **Start menu › CordCap › Remove CordCap**. This deletes everything CordCap added: the sign-in task, shortcuts, files, and Discord's GPU and NVIDIA settings. Then Discord restarts normally.

## Build it yourself

You only need Windows. The C# compiler that ships with the .NET Framework builds it:

```
src\build.cmd
```

The script writes `CordCap.exe` next to the `src` folder. All the code is in `src/CordCap.cs`.

## How it works, briefly

- **The cap:** `JOBOBJECT_CPU_RATE_CONTROL_INFORMATION` with a hard cap on a named job. A process that already belongs to another job can only join an empty one, so CordCap makes a fresh job for each Discord start, then catches Discord's launcher so every process inherits it.
- **Restarting CordCap doesn't restart Discord.** The job's name is saved, and a read-only handle inside Discord keeps it alive, so a new CordCap finds the job and takes it over.
- **Knowing when Discord is busy:**
  - the foreground-window event
  - the window under the mouse
  - WASAPI audio sessions (an active microphone session means a call)
  - per-process video decoder use from the `GPU Engine` performance counters
- **GPUs:** found through DXGI. The per-program choice is the `UserGpuPreferences` registry value. Whether a switch worked is checked with the `GPU Process Memory` performance counters.
- **NVIDIA:** settings go through NVIDIA's driver-settings API (NvAPI DRS), run in a short-lived helper process.

## License

[MIT](LICENSE)
