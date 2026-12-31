# Fan Lights

A small Windows app with one button that turns the RGB lights on your CPU cooler and case fans on or off.

- It controls **lights only**. Your fans keep spinning at the same speed.
- **OFF is remembered.** The app starts with Windows and keeps the lights off until you turn them on again.
- On the supported Gigabyte controller, ON starts a colour cycle. Through OpenRGB, ON brings back the lighting you had before, or a colour cycle if there was none.

## Will it work on my PC?

| Hardware | How | Status |
| --- | --- | --- |
| Gigabyte Z890 AORUS ELITE WIFI7, ITE controller with USB ID `048D:5711`, Windows 11 | Directly | **Tested on real hardware:** the ON and OFF buttons work |
| Other Gigabyte boards with the same controller, `048D:5711` | Directly | May work, not tested |
| Other motherboards, coolers, LED strips and cases that [OpenRGB](https://openrgb.org) supports | Through OpenRGB | Should work, **not tested on real hardware**, only against a simulated OpenRGB |
| Anything else | | Not supported |

To check for the Gigabyte controller, open Device Manager and look under **Human Interface Devices**. In a device's **Properties > Details > Hardware Ids**, look for `VID_048D&PID_5711`. If it is there, the app always uses it directly and never uses OpenRGB.

The fans and cooler must be plugged into a header or controller that software can control. Fans with their own remote, a case button or no data cable cannot be switched.

### Using it with OpenRGB

OpenRGB is a separate free program. It is not included here.

1. Check that OpenRGB supports your hardware, and read its warnings for your board.
2. Install OpenRGB from [openrgb.org](https://openrgb.org). Some boards need it to run as administrator, or need the PawnIO driver.
3. Make sure your lights work in OpenRGB itself. For addressable (ARGB) headers, set the number of LEDs there.
4. Start its server on the **SDK Server** tab.
5. Set OpenRGB to start with Windows with its server on. Without it, Fan Lights cannot keep the lights off after a restart.

Good to know:

- Only devices that OpenRGB lists as motherboard, cooler, LED strip or case are switched. RAM, graphics cards, keyboards, mice and everything else are left alone. The window shows which devices are affected.
- OFF uses the device's "Off" mode. If there is none, it sets every colour to black. A device with neither is reported as failed.
- Fan Lights only connects to OpenRGB on the same PC, on its standard port 6742.
- "Lights are OFF" means OpenRGB reports the change for every device. Neither program can see the lights.
- A header with its LED count set to 0 in OpenRGB may stay lit.

**Restarting:** the app is designed to keep the lights off after a restart, but this has not been confirmed with a full restart test yet. The lights may show briefly while the PC starts.

## Build

You need Windows with .NET Framework 4.x, which is part of Windows 10 and 11. There is nothing else to install.

1. Download or clone this repository.
2. Put the folder where you want to keep it. Windows will start the app from there.
3. Double-click `build.cmd`. It creates `FanLights.exe` in the same folder.

## Use

1. Open `FanLights.exe`. Administrator rights are not needed.
2. Click the big button to turn the lights off or on.
3. Closing the window keeps the app running near the clock. Right-click its icon there for **Turn on**, **Turn off**, **Open** and **Exit**.

Leave the app running while the lights are off. It sends OFF again every minute in case something else turns them on.

The app cannot see your lights. On the Gigabyte controller, "Lights are OFF" means that every command was sent without an error.

For troubleshooting, `FanLights.exe --info` shows which controller or OpenRGB devices were found, without changing the lights. The answer is written to `%APPDATA%\FanLights\log.txt`.

## What it changes on your PC

| Change | When | How to undo it |
| --- | --- | --- |
| Adds itself to startup: `FanLights` in `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` | When you click OFF | Delete that value, or disable Fan Lights in Task Manager > Startup apps |
| Creates `%APPDATA%\FanLights` with your choice, a log and, with OpenRGB, your previous lighting | When you use it | Exit the app and delete the folder |
| Gigabyte controller only: saves the lighting state in the controller's own memory | When you click ON or OFF | Set your lighting again in your motherboard's lighting software |
| With OpenRGB: changes the mode and colours of the listed devices. The app does not ask OpenRGB to save them in the device, but some modes save themselves | When you click ON or OFF, and every minute while OFF | Click ON, or set your lighting in OpenRGB |
| Stops SignalRGB from starting with Windows, if it is installed | On your first click | Enable SignalRGB in Task Manager > Startup apps, or double-click `signalrgb-startup-backup.reg` in `%APPDATA%\FanLights` |
| Asks SignalRGB to close, if it is running | When you click ON or OFF | Open SignalRGB again |

SignalRGB controls the same lights, so it would override ON and OFF. The app never forces it to close and never uninstalls it.

The app looks for lights it can switch first. If it finds neither the Gigabyte controller nor a running OpenRGB server with suitable devices, a click shows an error and none of the startup, SignalRGB or lighting changes are made. Only a log file is written.

Other lighting programs, such as GIGABYTE Control Center, are left alone and may turn the lights back on.

## Uninstall

1. If you want your lights back, click ON first.
2. Right-click the icon near the clock and choose **Exit**.
3. Undo the changes in the table above. Restore SignalRGB's startup setting before you delete `%APPDATA%\FanLights`, because the backup is in that folder.
4. Delete the folder with `FanLights.exe`.

## Tests

`python tests/test_openrgb.py` tests the OpenRGB part against a simulated server. It needs Python 3 and does not touch real lights.

## Disclaimer

Use this at your own risk. It sends commands directly to a hardware controller and writes to its memory. There is no warranty; see [LICENSE](LICENSE).

This project is not affiliated with or endorsed by Gigabyte, ITE, OpenRGB or SignalRGB. Product names belong to their owners.

## Credits

Thanks to the [OpenRGB](https://openrgb.org) project, whose work documents how the Gigabyte controller and the OpenRGB network protocol are used. The code here was written separately and does not include OpenRGB code.
