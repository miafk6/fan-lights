# Fan Lights

A small Windows app with one button that turns the RGB lights on your CPU cooler and case fans on or off.

<img src="docs/off-dark.png" width="270" alt="Fan Lights window: lights are off"> <img src="docs/on-dark.png" width="270" alt="Fan Lights window: lights are on"> <img src="docs/on-light.png" width="270" alt="Fan Lights window in light mode">

- It controls **lights only**. Your fans keep spinning at the same speed.
- **OFF is remembered.** The app starts with Windows and keeps the lights off until you turn them on again.
- ON starts a colour cycle. There are no other effects or colours.

## Will it work on my PC?

Only if your lights are driven by one particular Gigabyte motherboard controller.

| Hardware | Status |
| --- | --- |
| Gigabyte Z890 AORUS ELITE WIFI7, ITE controller with USB ID `048D:5711`, Windows 11 | Tested: the ON and OFF buttons work |
| Other Gigabyte boards with the same controller, `048D:5711` | May work, not tested |
| Other motherboard brands or other lighting controllers | Not supported |

To check your controller, open Device Manager and look under **Human Interface Devices**. In a device's **Properties > Details > Hardware Ids**, look for `VID_048D&PID_5711`.

The fans and cooler must be plugged into the motherboard's RGB headers. Fans with their own remote, case button or separate USB hub are not affected.

**Restarting:** the app is designed to keep the lights off after a restart, but this has not been confirmed with a full restart test yet. The lights may show briefly while the PC starts.

## Build

You need Windows with .NET Framework 4.x, which is part of Windows 10 and 11. There is nothing else to install.

1. Download or clone this repository.
2. Put the folder where you want to keep it. Windows will start the app from there.
3. Double-click `build.cmd`. It creates `FanLights.exe` in the same folder.

## Use

1. Open `FanLights.exe`. Administrator rights are not needed.
2. Click the big button to turn the lights off or on.
3. The window follows the Windows light or dark mode.
4. Closing the window keeps the app running near the clock. Right-click its icon there for **Open Fan Lights**, **Turn lights on**, **Turn lights off** and **Exit**.

Leave the app running while the lights are off. It sends OFF again every minute in case something else turns them on.

The app cannot see your lights. "Lights are off" means that every command was sent without an error.

For troubleshooting, `FanLights.exe --info` asks the controller for its name without changing the lights. The answer is written to `%APPDATA%\FanLights\log.txt`.

To test the window after changing the code, run `powershell -ExecutionPolicy Bypass -File tests\test_window.ps1`. It uses a separate copy that cannot reach your lights.

## What it changes on your PC

| Change | When | How to undo it |
| --- | --- | --- |
| Adds itself to startup: `FanLights` in `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` | When you click OFF | Delete that value, or disable Fan Lights in Task Manager > Startup apps |
| Creates `%APPDATA%\FanLights` with your choice and a log | When you use it | Exit the app and delete the folder |
| Saves the lighting state in the controller's own memory | When you click ON or OFF | Set your lighting again in your motherboard's lighting software |
| Stops SignalRGB from starting with Windows, if it is installed | On your first click | Enable SignalRGB in Task Manager > Startup apps, or double-click `signalrgb-startup-backup.reg` in `%APPDATA%\FanLights` |
| Asks SignalRGB to close, if it is running | When you click ON or OFF | Open SignalRGB again |

SignalRGB controls the same lights, so it would override ON and OFF. The app never forces it to close and never uninstalls it.

The app looks for the lighting controller first. If your PC does not have a supported one, a click shows an error and none of the startup, SignalRGB or lighting changes are made. Only a log file is written.

Other lighting programs, such as GIGABYTE Control Center, are left alone and may turn the lights back on.

## Uninstall

1. If you want your lights back, click ON first.
2. Right-click the icon near the clock and choose **Exit**.
3. Undo the changes in the table above. Restore SignalRGB's startup setting before you delete `%APPDATA%\FanLights`, because the backup is in that folder.
4. Delete the folder with `FanLights.exe`.

## Disclaimer

Use this at your own risk. It sends commands directly to a hardware controller and writes to its memory. There is no warranty; see [LICENSE](LICENSE).

This project is not affiliated with or endorsed by Gigabyte, ITE or SignalRGB. Product names belong to their owners.

## Credits

Thanks to the [OpenRGB](https://openrgb.org) project, whose work documents how this controller is used. The code here was written separately and does not include OpenRGB code.
