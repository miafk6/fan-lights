// Fan Lights - turns the motherboard-driven RGB lights on or off and keeps them off.
// C# 5 / .NET Framework 4.x. Build with build.cmd. No administrator rights needed.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

[assembly: System.Reflection.AssemblyTitle("Fan Lights")]
[assembly: System.Reflection.AssemblyProduct("Fan Lights")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]

namespace FanLights
{
    // ---------------------------------------------------------------- packets

    /// <summary>One 64-byte feature report, plus how long to wait after sending it.</summary>
    internal sealed class Packet
    {
        public readonly string Name;
        public readonly byte[] Data;
        public readonly int DelayMs;

        public Packet(string name, int delayMs, params byte[] head)
        {
            Name = name;
            DelayMs = delayMs;
            Data = new byte[Protocol.ReportLength];
            Array.Copy(head, Data, head.Length);
        }
    }

    /// <summary>Builds packets only; nothing in here talks to hardware.</summary>
    internal static class Protocol
    {
        public const int ReportLength = 64;
        public const byte ReportId = 0xCC;
        public const int FlagSave = 1;
        public const int FlagLampArray = 2;

        private const int LedCount = 11;
        private const int GapMs = 5;

        public static Packet InfoQuery()
        {
            return new Packet("info query", GapMs, ReportId, 0x60, 0x00);
        }

        public static List<Packet> Lights(bool on, int flags, bool saveToFlash)
        {
            List<Packet> list = new List<Packet>();
            if ((flags & FlagLampArray) != 0)
                list.Add(new Packet("LampArray off", GapMs, ReportId, 0x48, 0x00));
            list.Add(new Packet("setup 31", GapMs, ReportId, 0x31, 0x00));
            list.Add(new Packet("headers use built-in effect", GapMs, ReportId, 0x32, 0x00));
            for (int i = 0; i < LedCount; i++)
                list.Add(on ? Effect(i, 4, 255, 800, 600, 7) : Effect(i, 1, 0, 0, 0, 0));
            list.Add(new Packet("apply", GapMs, ReportId, 0x28, 0xFF, 0x07));

            if (saveToFlash && (flags & FlagSave) != 0)
            {
                list.Add(new Packet("save prepare", 20, ReportId, 0x47, 0x01));
                list.Add(new Packet("save to flash", GapMs, ReportId, 0x5E, 0x00));
            }
            return list;
        }

        // Colour (bytes 14-17) stays 0: OFF needs black, and colour cycle ignores it.
        private static Packet Effect(int led, byte type, byte brightness, int period0, int period1, byte param0)
        {
            Packet p = new Packet("effect LED " + led, GapMs, ReportId,
                (byte)(led < 8 ? 0x20 + led : 0x90 + (led - 8)));
            PutLittleEndian(p.Data, 2, 1 << led, 4);
            p.Data[11] = type;
            p.Data[12] = brightness;
            PutLittleEndian(p.Data, 22, period0, 2);
            PutLittleEndian(p.Data, 24, period1, 2);
            p.Data[30] = param0;
            return p;
        }

        private static void PutLittleEndian(byte[] data, int offset, int value, int count)
        {
            for (int i = 0; i < count; i++)
                data[offset + i] = (byte)(value >> (8 * i));
        }
    }

    // ------------------------------------------------------------- controller

    internal sealed class ControllerInfo
    {
        public int Flags;
        public string Product;
        public byte[] Raw;
        public int Attempts;
    }

    /// <summary>The Gigabyte/ITE RGB controller, reached through its vendor HID collection.</summary>
    internal sealed class Controller : IDisposable
    {
        private const ushort VendorId = 0x048D;
        private const ushort ProductId = 0x5711;
        private const ushort UsagePage = 0xFF89;
        private const ushort Usage = 0x00CC;

        private readonly SafeFileHandle handle;

        private Controller(SafeFileHandle handle)
        {
            this.handle = handle;
        }

        public void Dispose()
        {
            handle.Dispose();
        }

        /// <summary>Runs an action on the controller while no other copy of this app is using it.</summary>
        public static void Use(Action<Controller> action)
        {
            using (Mutex gate = new Mutex(false, @"Local\FanLights.Controller"))
            {
                bool owned = false;
                try
                {
                    try { owned = gate.WaitOne(10000); }
                    catch (AbandonedMutexException) { owned = true; }
                    if (!owned)
                        throw new IOException("The lighting controller is busy. Please try again.");
                    using (Controller c = Open())
                        action(c);
                }
                finally
                {
                    if (owned) gate.ReleaseMutex();
                }
            }
        }

        /// <summary>Throws if this PC does not have the controller. Sends nothing.</summary>
        public static void CheckPresent()
        {
            Use(delegate { });
        }

        /// <summary>
        /// Another lighting program can overwrite the answer between our two calls, so a bad
        /// answer is asked for again. Nothing is sent to the lights until one is valid.
        /// </summary>
        public ControllerInfo QueryInfo()
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    ControllerInfo info = TryQueryInfo();
                    info.Attempts = attempt;
                    return info;
                }
                catch (InvalidDataException ex)
                {
                    if (attempt == 40)
                        throw new IOException(ex.Message + " (Another lighting program may be using the controller.)");
                    Thread.Sleep(7 + attempt % 11); // uneven, so it does not stay in step with the other program
                }
            }
        }

        private ControllerInfo TryQueryInfo()
        {
            Send(Protocol.InfoQuery());
            byte[] reply = new byte[Protocol.ReportLength];
            reply[0] = Protocol.ReportId;
            if (!Native.HidD_GetFeature(handle, reply, reply.Length))
                throw new IOException("The lighting controller did not answer: " + LastError());

            StringBuilder name = new StringBuilder();
            for (int i = 12; i < 40 && reply[i] != 0; i++)
            {
                // Also catches a reply that belongs to another program's request.
                if (reply[i] < 0x20 || reply[i] > 0x7E)
                    throw new InvalidDataException("Unexpected answer from the lighting controller: " + Text.Hex(reply));
                name.Append((char)reply[i]);
            }
            if (reply[0] != Protocol.ReportId || !name.ToString().StartsWith("IT5711", StringComparison.Ordinal))
                throw new InvalidDataException("Unexpected answer from the lighting controller: " + Text.Hex(reply));

            ControllerInfo info = new ControllerInfo();
            info.Flags = reply[11];
            info.Product = name.ToString().Trim();
            info.Raw = reply;
            return info;
        }

        public void SetLights(bool on, bool saveToFlash)
        {
            ControllerInfo info = QueryInfo();
            foreach (Packet p in Protocol.Lights(on, info.Flags, saveToFlash))
                Send(p);
        }

        private void Send(Packet p)
        {
            if (!Native.HidD_SetFeature(handle, p.Data, p.Data.Length))
                throw new IOException("Sending \"" + p.Name + "\" to the lighting controller failed: " + LastError());
            Thread.Sleep(p.DelayMs);
        }

        private static string LastError()
        {
            return new Win32Exception(Marshal.GetLastWin32Error()).Message;
        }

        private static Controller Open()
        {
            Guid hid;
            Native.HidD_GetHidGuid(out hid);
            IntPtr set = Native.SetupDiGetClassDevs(ref hid, null, IntPtr.Zero, Native.PresentDeviceInterfaces);
            if (set == Native.InvalidHandle)
                throw new IOException("Could not list HID devices: " + LastError());

            string openError = null;
            try
            {
                Native.InterfaceData item = new Native.InterfaceData();
                item.Size = Marshal.SizeOf(typeof(Native.InterfaceData));
                for (int i = 0; Native.SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hid, i, ref item); i++)
                {
                    string path = GetPath(set, ref item);
                    if (path == null || path.IndexOf("vid_048d&pid_5711", StringComparison.OrdinalIgnoreCase) < 0)
                        continue;

                    SafeFileHandle h = Native.CreateFile(path, Native.GenericReadWrite, Native.ShareReadWrite,
                        IntPtr.Zero, Native.OpenExisting, 0, IntPtr.Zero);
                    if (h.IsInvalid)
                    {
                        openError = LastError();
                        h.Dispose();
                        continue;
                    }
                    if (IsLightingCollection(h))
                        return new Controller(h);
                    h.Dispose();
                }
            }
            finally
            {
                Native.SetupDiDestroyDeviceInfoList(set);
            }

            throw new IOException("The Gigabyte lighting controller (USB 048D:5711) was not found or could not be opened."
                + (openError == null ? "" : " " + openError));
        }

        private static string GetPath(IntPtr set, ref Native.InterfaceData item)
        {
            int needed;
            Native.SetupDiGetDeviceInterfaceDetail(set, ref item, IntPtr.Zero, 0, out needed, IntPtr.Zero);
            if (needed <= 0) return null;
            IntPtr buffer = Marshal.AllocHGlobal(needed);
            try
            {
                Marshal.WriteInt32(buffer, IntPtr.Size == 8 ? 8 : 6); // cbSize of the fixed part
                if (!Native.SetupDiGetDeviceInterfaceDetail(set, ref item, buffer, needed, out needed, IntPtr.Zero))
                    return null;
                return Marshal.PtrToStringUni(new IntPtr(buffer.ToInt64() + 4));
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private static bool IsLightingCollection(SafeFileHandle h)
        {
            Native.Attributes a = new Native.Attributes();
            a.Size = Marshal.SizeOf(typeof(Native.Attributes));
            if (!Native.HidD_GetAttributes(h, ref a) || a.VendorId != VendorId || a.ProductId != ProductId)
                return false;

            IntPtr parsed;
            if (!Native.HidD_GetPreparsedData(h, out parsed)) return false;
            try
            {
                Native.Caps caps;
                return Native.HidP_GetCaps(parsed, out caps) == Native.HidpStatusSuccess
                    && caps.UsagePage == UsagePage && caps.Usage == Usage
                    && caps.FeatureReportByteLength == Protocol.ReportLength;
            }
            finally
            {
                Native.HidD_FreePreparsedData(parsed);
            }
        }
    }

    internal static class Native
    {
        public static readonly IntPtr InvalidHandle = new IntPtr(-1);
        public const int PresentDeviceInterfaces = 0x12;
        public const uint GenericReadWrite = 0xC0000000;
        public const uint ShareReadWrite = 3;
        public const uint OpenExisting = 3;
        public const int HidpStatusSuccess = 0x00110000;

        [StructLayout(LayoutKind.Sequential)]
        public struct InterfaceData
        {
            public int Size;
            public Guid Class;
            public int Flags;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Attributes
        {
            public int Size;
            public ushort VendorId;
            public ushort ProductId;
            public ushort Version;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Caps
        {
            public ushort Usage;
            public ushort UsagePage;
            public ushort InputReportByteLength;
            public ushort OutputReportByteLength;
            public ushort FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 27)]
            public ushort[] Rest;
        }

        [DllImport("hid.dll")]
        public static extern void HidD_GetHidGuid(out Guid guid);
        [DllImport("hid.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool HidD_GetAttributes(SafeFileHandle h, ref Attributes a);
        [DllImport("hid.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr data);
        [DllImport("hid.dll")]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool HidD_FreePreparsedData(IntPtr data);
        [DllImport("hid.dll")]
        public static extern int HidP_GetCaps(IntPtr data, out Caps caps);
        [DllImport("hid.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool HidD_SetFeature(SafeFileHandle h, byte[] data, int length);
        [DllImport("hid.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool HidD_GetFeature(SafeFileHandle h, byte[] data, int length);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr SetupDiGetClassDevs(ref Guid guid, string enumerator, IntPtr parent, int flags);
        [DllImport("setupapi.dll", SetLastError = true)]
        public static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr info, ref Guid guid, int index, ref InterfaceData data);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref InterfaceData data, IntPtr detail, int size, out int needed, IntPtr info);
        [DllImport("setupapi.dll")]
        public static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);

        [StructLayout(LayoutKind.Sequential)]
        public struct UniqueProcess
        {
            public int ProcessId;
            public uint StartLow;
            public uint StartHigh;
        }

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        public static extern int RmStartSession(out uint session, int flags, StringBuilder key);
        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        public static extern int RmRegisterResources(uint session, uint fileCount, string[] files,
            uint processCount, UniqueProcess[] processes, uint serviceCount, string[] services);
        [DllImport("rstrtmgr.dll")]
        public static extern int RmShutdown(uint session, uint flags, IntPtr progress);
        [DllImport("rstrtmgr.dll")]
        public static extern int RmEndSession(uint session);

        // ---- window

        public const int DpiChanged = 0x02E0, SettingChange = 0x001A, SysColorChange = 0x0015;
        public const int DwmDarkMode = 20, DwmCorners = 33, DwmCaptionColor = 35;
        private const int GetClientAreaAnimation = 0x1042;

        [StructLayout(LayoutKind.Sequential)]
        public struct Rect
        {
            public int Left, Top, Right, Bottom;
        }

        [DllImport("user32.dll")]
        public static extern bool DestroyIcon(IntPtr icon);
        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr window);
        [DllImport("user32.dll")]
        private static extern bool AdjustWindowRectExForDpi(ref Rect r, int style, bool menu, int exStyle, uint dpi);
        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr window, int index);
        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
        private static extern bool SystemParametersInfo(int action, int param, out int value, int flags);
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        public static int DpiOf(IntPtr window)
        {
            try { return (int)GetDpiForWindow(window); }
            catch (EntryPointNotFoundException) { return 96; } // before Windows 10 1607
        }

        /// <summary>Sizes the inside of a window; Windows Forms would use the frame size of the main screen.</summary>
        public static void SetClientSize(IntPtr window, int width, int height, int dpi)
        {
            Rect r = new Rect();
            r.Right = width;
            r.Bottom = height;
            try { AdjustWindowRectExForDpi(ref r, GetWindowLong(window, -16), false, GetWindowLong(window, -20), (uint)dpi); }
            catch (EntryPointNotFoundException) { r.Right += 16; r.Bottom += 39; }
            SetWindowPos(window, IntPtr.Zero, 0, 0, r.Right - r.Left, r.Bottom - r.Top, 0x16); // only the size
        }

        /// <summary>Attributes unknown to an older Windows are ignored.</summary>
        public static void SetWindowAttribute(IntPtr window, int attribute, int value)
        {
            DwmSetWindowAttribute(window, attribute, ref value, 4);
        }

        public static bool AnimationsEnabled()
        {
            int on;
            return !SystemParametersInfo(GetClientAreaAnimation, 0, out on, 0) || on != 0;
        }
    }

    // ------------------------------------------------------ state, log, startup

    internal static class Text
    {
        public static string Hex(byte[] data)
        {
            return BitConverter.ToString(data).Replace('-', ' ');
        }
    }

    internal static class Store
    {
        public static readonly string Folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FanLights");
        private static readonly string StateFile = Path.Combine(Folder, "state.txt");
        private static readonly string LogFile = Path.Combine(Folder, "log.txt");
        private static readonly object LogLock = new object();

        public static bool HasChoice()
        {
            return File.Exists(StateFile);
        }

        /// <summary>True when the user's saved choice is OFF. No file means the user never chose.</summary>
        public static bool WantsOff()
        {
            if (!File.Exists(StateFile)) return false;
            return File.ReadAllText(StateFile).Trim().Equals("off", StringComparison.OrdinalIgnoreCase);
        }

        public static void Save(bool on)
        {
            Directory.CreateDirectory(Folder);
            string temp = StateFile + ".tmp";
            File.WriteAllText(temp, on ? "on" : "off");
            if (File.Exists(StateFile)) File.Replace(temp, StateFile, null);
            else File.Move(temp, StateFile);
        }

        /// <summary>Logging must never stop the lights from being switched, so failures are ignored.</summary>
        public static void Log(string message)
        {
            lock (LogLock)
            {
                try
                {
                    Directory.CreateDirectory(Folder);
                    FileInfo f = new FileInfo(LogFile);
                    if (f.Exists && f.Length > 512 * 1024) f.Delete();
                    File.AppendAllText(LogFile, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + message + Environment.NewLine);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>Start with Windows. Set by the first click on OFF and then kept.</summary>
    internal static class StartupSetting
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string ValueName = "FanLights";

        public static bool Enabled
        {
            get
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && k.GetValue(ValueName) != null;
            }
            set
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (value) k.SetValue(ValueName, "\"" + Application.ExecutablePath + "\" --startup");
                    else k.DeleteValue(ValueName, false);
                }
            }
        }
    }

    // -------------------------------------------------------------- SignalRGB

    /// <summary>
    /// Turns one autostart entry off the way Task Manager does. The original value is kept in a
    /// .reg file; double-clicking that file puts it back exactly.
    /// </summary>
    internal static class Autostart
    {
        /// <summary>Keys are paths under HKEY_CURRENT_USER. Returns true if this call disabled the entry.</summary>
        public static bool Disable(string runKey, string approvedKey, string name, string backupFile)
        {
            using (RegistryKey run = Registry.CurrentUser.OpenSubKey(runKey))
                if (run == null || run.GetValue(name) == null) return false; // does not autostart

            using (RegistryKey approved = Registry.CurrentUser.CreateSubKey(approvedKey))
            {
                object current = approved.GetValue(name);
                byte[] bytes = current as byte[];
                if (current != null && bytes == null)
                    throw new InvalidDataException("Its startup setting has an unexpected format.");
                if (bytes != null && bytes.Length > 0 && (bytes[0] & 1) != 0) return false; // already disabled

                // The first backup is the original; never replace it.
                if (!File.Exists(backupFile))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(backupFile));
                    string value = bytes == null ? "-" : "hex:" + BitConverter.ToString(bytes).Replace('-', ',');
                    File.WriteAllText(backupFile, "Windows Registry Editor Version 5.00\r\n\r\n[HKEY_CURRENT_USER\\"
                        + approvedKey + "]\r\n\"" + name + "\"=" + value + "\r\n", Encoding.Unicode);
                }

                byte[] disabled = new byte[12];
                disabled[0] = 3;
                BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()).CopyTo(disabled, 4);
                approved.SetValue(name, disabled, RegistryValueKind.Binary);
                return true;
            }
        }
    }

    /// <summary>SignalRGB drives the same controller, so it has to be closed for ON and OFF to last.</summary>
    internal static class SignalRgb
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        private static readonly string[] ProcessNames = { "SignalRgb", "SignalRgbLauncher" };

        public static bool IsRunning()
        {
            return ProcessIds().Count > 0;
        }

        /// <summary>The user's app and launcher only; the background service is never touched.</summary>
        private static List<int> ProcessIds()
        {
            List<int> ids = new List<int>();
            using (Process self = Process.GetCurrentProcess())
                foreach (string name in ProcessNames)
                    foreach (Process p in Process.GetProcessesByName(name))
                        using (p)
                            if (p.SessionId == self.SessionId) ids.Add(p.Id);
            return ids;
        }

        public static void DisableAutostart()
        {
            string backup = Path.Combine(Store.Folder, "signalrgb-startup-backup.reg");
            if (Autostart.Disable(RunKey, ApprovedKey, "SignalRgb", backup))
                Store.Log("SignalRGB no longer starts with Windows. Previous setting: " + backup);
        }

        /// <summary>Asks SignalRGB to exit. It may refuse; it is never forced.</summary>
        public static void RequestExit()
        {
            List<int> ids = ProcessIds();
            if (ids.Count == 0) return;
            string result = GracefulExit.Request(ids);
            // One program that cannot be asked makes the whole request fail, so ask one by one.
            if (result != null && ids.Count > 1)
                foreach (int id in ids) result = GracefulExit.Request(new List<int> { id }) ?? result;
            Store.Log("Asked SignalRGB to close: " + (result ?? "accepted"));
        }

    }

    /// <summary>Windows Restart Manager, used without its force option.</summary>
    internal static class GracefulExit
    {
        /// <summary>Returns null if every program exited, otherwise the reason. Can take about 30 s.</summary>
        public static string Request(List<int> processIds)
        {
            List<Native.UniqueProcess> targets = new List<Native.UniqueProcess>();
            foreach (int id in processIds)
            {
                try
                {
                    using (Process p = Process.GetProcessById(id))
                    {
                        long started = p.StartTime.ToFileTimeUtc();
                        Native.UniqueProcess u = new Native.UniqueProcess();
                        u.ProcessId = id;
                        u.StartLow = (uint)started;
                        u.StartHigh = (uint)(started >> 32);
                        targets.Add(u);
                    }
                }
                catch (ArgumentException) { }         // already gone
                catch (InvalidOperationException) { } // already gone
            }
            if (targets.Count == 0) return null;

            uint session;
            int code = Native.RmStartSession(out session, 0, new StringBuilder(64));
            if (code == 0)
            {
                try
                {
                    code = Native.RmRegisterResources(session, 0, null, (uint)targets.Count, targets.ToArray(), 0, null);
                    if (code == 0) code = Native.RmShutdown(session, 0, IntPtr.Zero); // 0 = do not force
                }
                finally
                {
                    Native.RmEndSession(session);
                }
            }
            return code == 0 ? null : new Win32Exception(code).Message + " (" + code + ")";
        }
    }

    // ------------------------------------------------------------- light actions

    internal static class Lights
    {
        /// <summary>Command line only: remembers and sends a choice without any SignalRGB handling.</summary>
        public static void Choose(bool on)
        {
            if (SignalRgb.IsRunning())
                throw new InvalidOperationException("SignalRGB is running. Close it first, or use the Fan Lights window.");
            Controller.CheckPresent();
            Store.Save(on);
            Send(on);
        }

        /// <summary>Sends the user's choice and saves it in the controller.</summary>
        public static void Send(bool on)
        {
            Controller.Use(delegate(Controller c) { c.SetLights(on, true); });
            Store.Log("Lights turned " + (on ? "ON" : "OFF") + " by user.");
        }

        /// <summary>
        /// Everything a click needs before the lights can be switched. Changes nothing and throws if
        /// this PC has no supported controller. Also throws if the choice cannot be saved, because it
        /// would then not last. Returns lesser problems, or null.
        /// </summary>
        public static string Prepare(bool on)
        {
            Controller.CheckPresent();
            try { Store.Save(on); }
            catch (Exception ex) { throw new IOException("The choice could not be saved: " + ex.Message, ex); }
            List<string> problems = new List<string>();
            if (!on) Try(problems, "Fan Lights could not be set to start with Windows", delegate { StartupSetting.Enabled = true; });
            Try(problems, "SignalRGB could not be stopped from starting with Windows", SignalRgb.DisableAutostart);
            return problems.Count == 0 ? null : string.Join("\r\n", problems.ToArray());
        }

        /// <summary>Sends OFF again if that is still the saved choice. Never writes to flash.</summary>
        public static void ReapplyOff()
        {
            Controller.Use(delegate(Controller c)
            {
                // Checked while holding the controller, so it cannot undo a newer ON.
                if (Store.WantsOff()) c.SetLights(false, false);
            });
        }

        private static void Try(List<string> problems, string what, Action action)
        {
            try { action(); }
            catch (Exception ex) { problems.Add(what + ": " + ex.Message); }
        }
    }

    // ------------------------------------------------------------------ look

    /// <summary>Colours of the window. Follows the Windows app mode and high contrast.</summary>
    internal sealed class Theme
    {
        private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

        public bool IsDark;
        public Color Back, Card, Line, Text, Muted, Accent, Idle, Danger, Button, ButtonText;

        public static Theme Current()
        {
            if (SystemInformation.HighContrast)
                return new Theme
                {
                    IsDark = SystemColors.Window.GetBrightness() < 0.5f,
                    Back = SystemColors.Window, Card = SystemColors.Window, Line = SystemColors.WindowText,
                    Text = SystemColors.WindowText, Muted = SystemColors.WindowText, Accent = SystemColors.Highlight,
                    Idle = SystemColors.GrayText, Danger = SystemColors.WindowText,
                    Button = SystemColors.Highlight, ButtonText = SystemColors.HighlightText
                };
            if (ReadFlag("AppsUseLightTheme"))
                return new Theme
                {
                    Back = Rgb(0xF5F6F8), Card = Rgb(0xFFFFFF), Line = Rgb(0xDDE1E7), Text = Rgb(0x16181D),
                    Muted = Rgb(0x5B6472), Accent = Rgb(0xFFB020), Idle = Rgb(0xA3ABB8), Danger = Rgb(0xC0342B),
                    Button = Rgb(0x16181D), ButtonText = Rgb(0xFFFFFF)
                };
            return new Theme
            {
                IsDark = true,
                Back = Rgb(0x14161A), Card = Rgb(0x1E2127), Line = Rgb(0x2E333C), Text = Rgb(0xF2F4F7),
                Muted = Rgb(0x9AA3AF), Accent = Rgb(0xFFB020), Idle = Rgb(0x5A6371), Danger = Rgb(0xFF7B72),
                Button = Rgb(0xF2F4F7), ButtonText = Rgb(0x14161A)
            };
        }

        /// <summary>The taskbar has its own light or dark setting.</summary>
        public static bool TaskbarIsLight()
        {
            return ReadFlag("SystemUsesLightTheme");
        }

        public static Color Mix(Color from, Color to, float amount)
        {
            return Color.FromArgb(Mix(from.A, to.A, amount), Mix(from.R, to.R, amount),
                Mix(from.G, to.G, amount), Mix(from.B, to.B, amount));
        }

        private static int Mix(int from, int to, float amount)
        {
            return (int)Math.Round(from + (to - from) * amount);
        }

        private static bool ReadFlag(string name)
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(PersonalizeKey))
            {
                object value = k == null ? null : k.GetValue(name);
                return !(value is int) || (int)value != 0; // Windows treats a missing value as light
            }
        }

        public static Color Rgb(int value)
        {
            return Color.FromArgb(255, Color.FromArgb(value));
        }
    }

    /// <summary>The fan symbol, used in the window, in the tray and for the program icon.</summary>
    internal static class FanArt
    {
        private const int Blades = 5;

        public static void Draw(Graphics g, float centerX, float centerY, float radius, Color color)
        {
            GraphicsState before = g.Save();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TranslateTransform(centerX, centerY);
            g.ScaleTransform(radius, radius);
            using (Brush fill = new SolidBrush(color))
            using (GraphicsPath blade = new GraphicsPath())
            {
                blade.AddBezier(Polar(0.30f, -14), Polar(0.55f, -34), Polar(0.85f, -22), Polar(1f, -4));
                blade.AddArc(-1f, -1f, 2f, 2f, -4, 38);
                blade.AddBezier(Polar(1f, 34), Polar(0.78f, 26), Polar(0.52f, 22), Polar(0.30f, 40));
                blade.CloseFigure();
                for (int i = 0; i < Blades; i++)
                {
                    g.FillPath(fill, blade);
                    g.RotateTransform(360f / Blades);
                }
                g.FillEllipse(fill, -0.2f, -0.2f, 0.4f, 0.4f);
            }
            g.Restore(before);
        }

        /// <summary>Off differs from on by a line through it, not only by colour.</summary>
        public static Icon TrayIcon(bool on, bool lightTaskbar)
        {
            int size = SystemInformation.SmallIconSize.Width;
            Color color = on
                ? Theme.Rgb(lightTaskbar ? 0xA86200 : 0xFFB020)
                : Theme.Rgb(lightTaskbar ? 0x4A5260 : 0xC3CAD4);
            using (Bitmap b = new Bitmap(size, size))
            {
                using (Graphics g = Graphics.FromImage(b))
                {
                    Draw(g, size / 2f, size / 2f, size / 2f - 0.5f, color);
                    if (!on)
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        float edge = size * 0.08f, thick = size / 10f;
                        g.CompositingMode = CompositingMode.SourceCopy; // cut a gap beside the line
                        using (Pen gap = new Pen(Color.Transparent, thick * 2.4f))
                            g.DrawLine(gap, edge, edge, size - edge, size - edge);
                        g.CompositingMode = CompositingMode.SourceOver;
                        using (Pen line = new Pen(color, thick))
                            g.DrawLine(line, edge, edge, size - edge, size - edge);
                    }
                }
                IntPtr handle = b.GetHicon();
                try
                {
                    using (Icon shared = Icon.FromHandle(handle))
                        return (Icon)shared.Clone();
                }
                finally
                {
                    Native.DestroyIcon(handle);
                }
            }
        }

        private static PointF Polar(float radius, float degrees)
        {
            double angle = degrees * Math.PI / 180;
            return new PointF((float)(radius * Math.Cos(angle)), (float)(radius * Math.Sin(angle)));
        }
    }

    internal static class Shapes
    {
        public static GraphicsPath Rounded(RectangleF r, float radius)
        {
            float d = radius * 2;
            GraphicsPath p = new GraphicsPath();
            p.AddArc(r.Left, r.Top, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    /// <summary>A real Button, so keyboard and screen readers work as usual; only the painting is ours.</summary>
    internal sealed class ActionButton : Button
    {
        public Theme Look;
        public float Dpi = 96;
        private bool hover, pressed;

        public ActionButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { pressed = e.Button == MouseButtons.Left; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { pressed = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Space) { pressed = true; Invalidate(); } base.OnKeyDown(e); }
        protected override void OnKeyUp(KeyEventArgs e) { pressed = false; Invalidate(); base.OnKeyUp(e); }
        protected override void OnLostFocus(EventArgs e) { pressed = false; Invalidate(); base.OnLostFocus(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Look.Back);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float unit = Dpi / 96, ring = 4 * unit; // room around the button for the focus ring
            Color fill = Look.Button, text = Look.ButtonText;
            if (!Enabled) { fill = Look.Card; text = Look.Muted; }
            else if (pressed) fill = Theme.Mix(fill, Look.Back, 0.24f);
            else if (hover) fill = Theme.Mix(fill, Look.Back, 0.12f);

            RectangleF body = new RectangleF(ring, ring, Width - 2 * ring, Height - 2 * ring);
            using (GraphicsPath p = Shapes.Rounded(body, 8 * unit))
            {
                using (Brush b = new SolidBrush(fill)) g.FillPath(b, p);
                if (!Enabled)
                    using (Pen line = new Pen(Look.Line, unit)) g.DrawPath(line, p);
            }
            if (Focused && ShowFocusCues)
            {
                RectangleF outer = new RectangleF(unit, unit, Width - 2 * unit, Height - 2 * unit);
                using (GraphicsPath p = Shapes.Rounded(outer, 11 * unit))
                using (Pen line = new Pen(Look.Text, 2 * unit)) g.DrawPath(line, p);
            }
            TextRenderer.DrawText(g, Text, Font, ClientRectangle, text,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }
    }

    /// <summary>The big fan. Amount is 0 for off and 1 for on; values between are used while fading.</summary>
    internal sealed class FanPicture : Control
    {
        public Theme Look;
        public float Dpi = 96;
        public float Amount;

        public FanPicture()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer, true);
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
            AccessibleRole = AccessibleRole.Graphic;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Look.Back);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float unit = Dpi / 96, x = Width / 2f, y = Height / 2f, radius = 68 * unit;

            if (Amount > 0)
                using (GraphicsPath halo = new GraphicsPath())
                {
                    float outer = 100 * unit;
                    halo.AddEllipse(x - outer, y - outer, 2 * outer, 2 * outer);
                    using (PathGradientBrush glow = new PathGradientBrush(halo))
                    {
                        Color accent = Look.Accent;
                        ColorBlend blend = new ColorBlend();
                        // From the edge to the middle; strongest just outside the ring.
                        blend.Positions = new float[] { 0f, 0.14f, 0.32f, 1f };
                        blend.Colors = new Color[] { Color.FromArgb(0, accent), Color.FromArgb((int)(22 * Amount), accent),
                            Color.FromArgb((int)(80 * Amount), accent), Color.FromArgb((int)(80 * Amount), accent) };
                        glow.InterpolationColors = blend;
                        g.FillPath(glow, halo);
                    }
                }

            using (Brush card = new SolidBrush(Look.Card))
                g.FillEllipse(card, x - radius, y - radius, 2 * radius, 2 * radius);
            using (Pen ring = new Pen(Theme.Mix(Look.Line, Look.Accent, Amount), 4 * unit))
                g.DrawEllipse(ring, x - radius, y - radius, 2 * radius, 2 * radius);
            FanArt.Draw(g, x, y, 48 * unit, Theme.Mix(Look.Idle, Look.Accent, Amount));
        }
    }

    /// <summary>A rounded box with a message that needs attention.</summary>
    internal sealed class NoticePanel : Panel
    {
        public Theme Look;
        public float Dpi = 96;
        public Color Mark;

        public NoticePanel()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Look.Back);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float unit = Dpi / 96;
            using (GraphicsPath p = Shapes.Rounded(new RectangleF(unit / 2, unit / 2, Width - unit, Height - unit), 8 * unit))
            {
                using (Brush b = new SolidBrush(Look.Card)) g.FillPath(b, p);
                using (Pen line = new Pen(Look.Line, unit)) g.DrawPath(line, p);
            }
            using (GraphicsPath p = Shapes.Rounded(new RectangleF(8 * unit, 12 * unit, 3 * unit, Height - 24 * unit), 1.5f * unit))
            using (Brush b = new SolidBrush(Mark)) g.FillPath(b, p);
        }
    }

    /// <summary>Tray menu in the colours of the window.</summary>
    internal sealed class MenuLook : ToolStripProfessionalRenderer
    {
        private readonly Theme look;

        public MenuLook(Theme look)
        {
            this.look = look;
            RoundedEdges = false;
        }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using (Brush b = new SolidBrush(look.Card)) e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using (Pen p = new Pen(look.Line)) e.Graphics.DrawRectangle(p, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected || !e.Item.Enabled) return;
            using (Brush b = new SolidBrush(Theme.Mix(look.Card, look.Text, 0.12f)))
                e.Graphics.FillRectangle(b, 4, 1, e.Item.Width - 8, e.Item.Height - 2);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            using (Pen p = new Pen(look.Line)) e.Graphics.DrawLine(p, 8, e.Item.Height / 2, e.Item.Width - 8, e.Item.Height / 2);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            Color color = e.Item.Enabled ? look.Text : Theme.Mix(look.Card, look.Muted, 0.6f);
            TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, e.TextRectangle, color, e.TextFormat);
        }
    }

    // --------------------------------------------------------------------- UI

    internal sealed class MainForm : Form
    {
        // Seconds between tries after start or resume: 0, 5, 15, 30, 60, then every 60.
        private static readonly int[] Gaps = { 5, 10, 15, 30, 60 };
        private const int AskUserAfterSeconds = 15;
        private const int FadeMs = 150;

        private readonly FanPicture fan = new FanPicture();
        private readonly Label status = new Label();
        private readonly Label detail = new Label();
        private readonly NoticePanel notice = new NoticePanel();
        private readonly Label noticeText = new Label();
        private readonly ActionButton action = new ActionButton();
        private readonly Label footerLeft = new Label();
        private readonly Label footerRight = new Label();

        private readonly NotifyIcon tray = new NotifyIcon();
        private readonly ContextMenuStrip menu = new ContextMenuStrip();
        private readonly ToolStripMenuItem onItem;
        private readonly ToolStripMenuItem offItem;
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        private readonly System.Windows.Forms.Timer waitTimer = new System.Windows.Forms.Timer();
        private readonly System.Windows.Forms.Timer fadeTimer = new System.Windows.Forms.Timer();
        private readonly RegisteredWaitHandle showWait;

        private int step;
        private bool busy;         // a worker is using the controller or the settings
        private bool userBusy;     // ... because of a click, so it is shown
        private bool resend;
        private bool wantsOff;
        private bool confirmed;    // the current choice was sent without an error since the app started
        private bool conflict;     // OFF is wanted, but SignalRGB is running
        private bool chosenOn;     // the last choice clicked
        private bool failedOn;     // which choice the current error is about
        private bool waiting;      // a choice was clicked, SignalRGB has not exited yet
        private bool closing;      // Windows is still asking SignalRGB to exit
        private bool askedUser;
        private DateTime waitStart;
        private int goneChecks;
        private string error;
        private string warning;    // a lesser problem with the last click
        private bool? connected;   // null = not checked yet
        private bool looking;
        private bool toldWindowError;
        private bool? clicked;     // a click made while OFF was being repeated in the background
        private bool canShow;
        private bool exiting;

        private Theme look = Theme.Current();
        private int dpi = 96;
        private Color dotColor;
        private float fadeFrom, fadeTo, fade = 1;
        private Stopwatch fadeClock;
        private int trayKey = -1;

        public MainForm(bool hidden, EventWaitHandle showSignal)
        {
            canShow = !hidden;
            Application.ThreadException += OnWindowError;

            Text = "Fan Lights";
            AutoScaleMode = AutoScaleMode.None; // sizes are set in Arrange for the DPI of the screen
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.Manual;
            DoubleBuffered = true;
            using (Stream s = typeof(MainForm).Assembly.GetManifestResourceStream("app.ico"))
                if (s != null) Icon = new Icon(s);

            foreach (Label l in new Label[] { status, detail, noticeText, footerLeft, footerRight })
            {
                l.UseMnemonic = false;
                l.AutoEllipsis = true;
            }
            status.TextAlign = ContentAlignment.MiddleCenter;
            detail.TextAlign = ContentAlignment.TopCenter;
            noticeText.TextAlign = ContentAlignment.MiddleLeft;
            footerLeft.TextAlign = ContentAlignment.MiddleLeft;
            footerRight.TextAlign = ContentAlignment.MiddleRight;
            action.Click += delegate { Act(); };
            notice.Controls.Add(noticeText);
            Controls.AddRange(new Control[] { action, fan, status, detail, notice, footerLeft, footerRight });

            onItem = new ToolStripMenuItem("Turn lights on", null, delegate { Choose(true); });
            offItem = new ToolStripMenuItem("Turn lights off", null, delegate { Choose(false); });
            ToolStripMenuItem open = new ToolStripMenuItem("Open Fan Lights", null, delegate { ShowWindow(); });
            open.Font = new Font(open.Font, FontStyle.Bold);
            menu.ShowImageMargin = false;
            menu.Items.AddRange(new ToolStripItem[] {
                open, new ToolStripSeparator(), onItem, offItem, new ToolStripSeparator(),
                new ToolStripMenuItem("Exit", null, delegate { ExitApp(); }) });
            menu.HandleCreated += delegate { Native.SetWindowAttribute(menu.Handle, Native.DwmCorners, 3); };
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += delegate { ShowWindow(); };

            IntPtr created = Handle; // needed for BeginInvoke while the window is still hidden
            fadeTimer.Interval = 15;
            fadeTimer.Tick += delegate { FadeStep(); };
            ReadState();
            Rectangle screen = Screen.PrimaryScreen.WorkingArea;
            Location = screen.Location;
            dpi = Native.DpiOf(Handle);
            Arrange();
            Location = new Point(screen.Left + (screen.Width - Width) / 2, screen.Top + Math.Max(0, (screen.Height - Height) / 2));
            ApplyTheme();
            tray.Visible = true;

            timer.Tick += delegate { NextTry(); };
            waitTimer.Interval = 1000;
            waitTimer.Tick += delegate { CheckSignalRgbGone(); };
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            showWait = ThreadPool.RegisterWaitForSingleObject(showSignal,
                delegate { Post(ShowWindow); }, null, Timeout.Infinite, false);
            RestartSchedule();
            LookForController();
        }

        // ---- window and tray

        protected override void SetVisibleCore(bool value)
        {
            base.SetVisibleCore(value && canShow);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!exiting && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
            }
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            timer.Stop();
            waitTimer.Stop();
            fadeTimer.Stop();
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            showWait.Unregister(null);
            tray.Visible = false;
            tray.Dispose();
            base.OnFormClosed(e);
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            switch (m.Msg)
            {
                case Native.DpiChanged:
                    dpi = (int)(m.WParam.ToInt64() & 0xFFFF);
                    Native.Rect r = (Native.Rect)Marshal.PtrToStructure(m.LParam, typeof(Native.Rect));
                    Location = new Point(r.Left, r.Top);
                    Arrange();
                    Invalidate(true);
                    break;
                case Native.SettingChange: // also sent when the light or dark mode changes
                case Native.SysColorChange:
                    if (IsHandleCreated) Post(ApplyTheme);
                    break;
            }
        }

        /// <summary>
        /// An error in the window must not show a .NET error box or stop the app from keeping the
        /// lights off. It goes to the log, and the user is told once.
        /// </summary>
        private void OnWindowError(object sender, ThreadExceptionEventArgs e)
        {
            Store.Log("ERROR in the window: " + e.Exception);
            if (toldWindowError) return;
            toldWindowError = true;
            tray.ShowBalloonTip(5000, "Fan Lights", "The window has a problem. Exit and reopen Fan Lights if it looks wrong.", ToolTipIcon.Warning);
        }

        private void ExitApp()
        {
            exiting = true;
            Close();
            Application.ExitThread(); // also ends the app if the window was never shown
        }

        private void ShowWindow()
        {
            canShow = true;
            ReadState();
            CheckConflict();
            RefreshView();
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
            LookForController();
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume) Post(RestartSchedule);
        }

        private void Post(Action work)
        {
            try { BeginInvoke(work); }
            catch (InvalidOperationException) { } // window is closing
        }

        /// <summary>For the footer only: opens the controller and closes it again, sends nothing.</summary>
        private void LookForController()
        {
            if (looking) return;
            looking = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool found = true;
                try { Controller.CheckPresent(); }
                catch (Exception) { found = false; }
                Post(delegate { looking = false; connected = found; RefreshView(); });
            });
        }

        // ---- keeping OFF applied

        private void RestartSchedule()
        {
            step = 0;
            NextTry();
        }

        private void NextTry()
        {
            ScheduleNext();
            Reapply();
        }

        private void ScheduleNext()
        {
            timer.Stop();
            timer.Interval = Gaps[Math.Min(step, Gaps.Length - 1)] * 1000;
            step++;
            timer.Start();
        }

        private void ReadState()
        {
            try
            {
                bool off = Store.WantsOff();
                if (off != wantsOff) { confirmed = false; error = null; }
                wantsOff = off;
            }
            catch (Exception ex)
            {
                error = "Could not read the saved setting: " + ex.Message;
            }
        }

        private void Reapply()
        {
            if (waiting) return;
            if (busy) { resend = true; return; }
            ReadState();
            CheckConflict();
            if (!wantsOff || conflict) { RefreshView(); return; }
            Run(false, Lights.ReapplyOff);
        }

        /// <summary>SignalRGB opened by the user is left alone; the user is told once each time it appears.</summary>
        private void CheckConflict()
        {
            if (waiting) return;
            bool before = conflict;
            conflict = wantsOff && SignalRgb.IsRunning();
            if (!conflict) return;
            confirmed = false;
            if (!before)
                tray.ShowBalloonTip(5000, "Fan Lights", "SignalRGB is running and may turn the lights on.", ToolTipIcon.Info);
        }

        // ---- user choices

        private void Act()
        {
            if (connected == false && error == null) LookForController();
            else Choose(NextChoice());
        }

        private bool NextChoice()
        {
            if (error != null) return failedOn; // try the same thing again
            return wantsOff && !conflict;
        }

        private void Choose(bool on)
        {
            if (busy && !userBusy)
            {
                clicked = on;
                RefreshView();
                return;
            }
            if (busy || closing || (waiting && on == chosenOn)) return;
            StopWaiting();
            chosenOn = on;
            busy = userBusy = true;
            warning = null;
            RefreshView();
            ThreadPool.QueueUserWorkItem(delegate
            {
                string failure = null, problems = null;
                try { problems = Lights.Prepare(on); }
                catch (Exception ex) { failure = ex.Message; }
                Post(delegate
                {
                    if (failure != null) { Finished(true, failure); return; }
                    busy = userBusy = false;
                    wantsOff = !on;
                    confirmed = false;
                    conflict = false;
                    error = null;
                    if (problems != null) Warn(problems);
                    if (SignalRgb.IsRunning()) WaitForSignalRgb();
                    else SendChoice();
                });
            });
        }

        private void SendChoice()
        {
            bool on = chosenOn;
            step = 0;
            ScheduleNext(); // OFF is repeated soon, in case something changes the lights right after
            Run(true, delegate { Lights.Send(on); });
        }

        private void WaitForSignalRgb()
        {
            waiting = closing = true;
            askedUser = false;
            goneChecks = 0;
            waitStart = DateTime.UtcNow;
            RefreshView();
            waitTimer.Start();
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { SignalRgb.RequestExit(); }
                catch (Exception ex) { Store.Log("ERROR asking SignalRGB to close: " + ex.Message); }
                Post(delegate { closing = false; RefreshView(); });
            });
        }

        private void StopWaiting()
        {
            waitTimer.Stop();
            waiting = false;
        }

        private void CheckSignalRgbGone()
        {
            if (!waiting) return;
            if (!SignalRgb.IsRunning())
            {
                // Gone for two checks and nobody still asking: it did not just restart itself.
                if (++goneChecks < 2 || closing) return;
                StopWaiting();
                SendChoice();
                return;
            }
            goneChecks = 0;
            if (askedUser || (DateTime.UtcNow - waitStart).TotalSeconds < AskUserAfterSeconds) return;
            askedUser = true;
            Store.Log("WARNING: SignalRGB is still running; asked the user to quit it.");
            RefreshView();
            if (!Visible) ShowWindow(); // the message is in the window
        }

        /// <summary>Does the work off the UI thread, then shows the real result.</summary>
        private void Run(bool byUser, Action work)
        {
            busy = true;
            userBusy = byUser;
            if (byUser) RefreshView();
            ThreadPool.QueueUserWorkItem(delegate
            {
                string failure = null;
                try { work(); }
                catch (Exception ex) { failure = ex.Message; }
                Post(delegate { Finished(byUser, failure); });
            });
        }

        private void Finished(bool byUser, string failure)
        {
            string previous = error;
            busy = userBusy = false;
            error = null;
            ReadState();
            CheckConflict();
            if (failure != null) { error = failure; failedOn = byUser && chosenOn; }
            bool about = byUser ? wantsOff != chosenOn : wantsOff; // the result is about the current choice
            confirmed = failure == null && !conflict && (about || confirmed);
            RefreshView();

            if (failure != null && failure != previous) Store.Log("ERROR: " + failure);
            if (failure == null && previous != null) Store.Log("Controller is working again.");
            if (clicked != null)
            {
                bool on = clicked.Value;
                clicked = null;
                resend = false;
                Choose(on);
            }
            else if (resend) { resend = false; Reapply(); }

            if (failure != null && byUser)
            {
                if (!Visible) ShowWindow(); // the message is in the window
            }
            else if (failure != null && previous == null)
                tray.ShowBalloonTip(5000, "Fan Lights", "The lights may still be on. " + Plain(failure), ToolTipIcon.Warning);
            LookForController();
        }

        private void Warn(string text)
        {
            Store.Log("WARNING: " + text.Replace("\r\n", " "));
            warning = text;
            if (!Visible) ShowWindow();
        }

        /// <summary>Technical messages in plain words. The original is in the log.</summary>
        private static string Plain(string failure)
        {
            if (failure.StartsWith("Unexpected answer"))
                return "The lighting controller gave an unclear answer. Another lighting program may be using it. Close that program and try again.";
            if (failure.StartsWith("Sending ") || failure.StartsWith("The lighting controller did not answer"))
                return "The lighting controller stopped responding. Try again. If it keeps happening, restart the PC.";
            if (failure.StartsWith("The Gigabyte lighting controller"))
                return "The lighting controller was not found, or another program is blocking it.";
            return failure;
        }

        // ---- display

        private void RefreshView()
        {
            string title, text, button, box = warning;
            Color mark = look.Accent;
            bool lit = false, enabled = true;
            bool startsWithWindows = StartupSetting.Enabled;
            detail.ForeColor = look.Muted;

            if (waiting)
            {
                title = "Waiting for SignalRGB";
                text = "It controls the same lights, so it has to close first.";
                button = "Waiting...";
                enabled = false;
                if (askedUser)
                    box = "SignalRGB is still open. Right-click its icon near the clock and quit it. Your lights turn "
                        + (chosenOn ? "on" : "off") + " as soon as it has closed.";
            }
            else if (userBusy || clicked != null)
            {
                title = button = (clicked ?? chosenOn) ? "Turning on..." : "Turning off...";
                text = "This takes a moment.";
                enabled = false;
            }
            else if (error != null)
            {
                title = failedOn ? "Lights did not turn on" : "Lights did not turn off";
                text = failedOn ? "They may still be off." : "They may still be on.";
                button = "Try again";
                box = Plain(error);
                mark = look.Danger;
            }
            else if (connected == false)
            {
                title = "No supported lights found";
                text = "This app needs a Gigabyte lighting controller that this PC does not seem to have.";
                button = "Check again";
                enabled = !looking;
            }
            else if (conflict)
            {
                title = "SignalRGB is running";
                text = "It may turn your lights on. Turn them off to close it.";
                button = "Turn lights off";
            }
            else if (!Store.HasChoice())
            {
                title = "Ready";
                text = "Turn your fan and cooler lights off, and they stay off until you turn them on.";
                button = "Turn lights off";
            }
            else if (wantsOff)
            {
                title = confirmed ? "Lights are off" : "Turning off...";
                text = !confirmed ? "This takes a moment."
                    : startsWithWindows ? "They stay off after a restart until you turn them on."
                    : "They stay off while Fan Lights is running.";
                button = "Turn lights on";
                enabled = confirmed;
            }
            else
            {
                // After a restart nothing has been sent yet, and the app cannot see the lights.
                title = confirmed ? "Lights are on" : "Lights are set to on";
                text = confirmed ? "They change colour slowly." : "This is your last choice.";
                button = "Turn lights off";
                lit = confirmed;
            }

            bool changed = status.Text != title;
            status.Text = title;
            detail.Text = text;
            action.Text = button;
            bool hadFocus = action.Focused;
            action.Enabled = enabled;
            if (enabled && (hadFocus || ActiveControl == null)) ActiveControl = action;
            fan.AccessibleName = lit ? "Fan, lit" : "Fan, not lit";
            noticeText.Text = box ?? "";
            notice.Mark = mark;
            if (notice.Visible != (box != null)) { notice.Visible = box != null; Arrange(); }
            notice.Invalidate();

            footerLeft.Text = connected == null ? "Looking for controller" : connected.Value ? "Gigabyte controller connected" : "No controller";
            dotColor = connected == true ? look.Text : look.Idle;
            footerRight.Text = startsWithWindows ? "Starts with Windows" : "Not in startup";
            onItem.Enabled = offItem.Enabled = !userBusy && clicked == null && !closing;

            StartFade(lit ? 1 : 0, changed);
            SetTray(lit, title);
            Invalidate();
        }

        private void SetTray(bool lit, string title)
        {
            tray.Text = "Fan Lights - " + title;
            int key = (lit ? 1 : 0) + (Theme.TaskbarIsLight() ? 2 : 0) + 4 * SystemInformation.SmallIconSize.Width;
            if (key == trayKey) return;
            trayKey = key;
            Icon old = tray.Icon;
            tray.Icon = FanArt.TrayIcon(lit, Theme.TaskbarIsLight());
            if (old != null) old.Dispose();
        }

        private void StartFade(float target, bool textChanged)
        {
            if (!textChanged && target == fadeTo) return;
            fadeFrom = fan.Amount;
            fadeTo = target;
            if (Visible && Native.AnimationsEnabled())
            {
                fade = 0;
                fadeClock = Stopwatch.StartNew();
                fadeTimer.Start();
            }
            else
            {
                fade = 1;
                fadeTimer.Stop();
            }
            ShowFade();
        }

        private void FadeStep()
        {
            fade = Math.Min(1, fadeClock.ElapsedMilliseconds / (float)FadeMs);
            if (fade >= 1) fadeTimer.Stop();
            ShowFade();
        }

        private void ShowFade()
        {
            fan.Amount = fadeFrom + (fadeTo - fadeFrom) * fade;
            fan.Invalidate();
            status.ForeColor = Theme.Mix(look.Back, look.Text, fade);
            detail.ForeColor = Theme.Mix(look.Back, look.Muted, fade);
        }

        private void ApplyTheme()
        {
            look = Theme.Current();
            BackColor = look.Back;
            fan.Look = action.Look = notice.Look = look;
            foreach (Label l in new Label[] { status, detail, footerLeft, footerRight }) l.BackColor = look.Back;
            footerLeft.ForeColor = footerRight.ForeColor = look.Muted;
            noticeText.BackColor = look.Card;
            noticeText.ForeColor = look.Text;
            menu.Renderer = new MenuLook(look);
            Native.SetWindowAttribute(Handle, Native.DwmDarkMode, look.IsDark ? 1 : 0);
            Native.SetWindowAttribute(Handle, Native.DwmCaptionColor, ColorTranslator.ToWin32(look.Back));
            RefreshView();
            ShowFade();
            Invalidate(true);
        }

        private int S(int size)
        {
            return (int)Math.Round(size * dpi / 96.0);
        }

        /// <summary>Places everything for the DPI of the screen the window is on.</summary>
        private void Arrange()
        {
            string plain = "Segoe UI", large = "Segoe UI Semibold";
            using (Font test = new Font("Segoe UI Variable Text", 10))
                if (test.Name == "Segoe UI Variable Text") { plain = test.Name; large = "Segoe UI Variable Display Semib"; }
            // Not disposed here: a control keeps its old font when the new one is equal.
            status.Font = new Font(large, S(28), GraphicsUnit.Pixel);
            detail.Font = new Font(plain, S(14), GraphicsUnit.Pixel);
            noticeText.Font = footerLeft.Font = footerRight.Font = new Font(plain, S(12), GraphicsUnit.Pixel);
            action.Font = new Font("Segoe UI Semibold", S(15), GraphicsUnit.Pixel);
            fan.Dpi = action.Dpi = notice.Dpi = dpi;

            Native.SetClientSize(Handle, S(400), S(520), dpi);
            int top = notice.Visible ? 8 : 40; // the picture moves up to make room for a message
            fan.SetBounds(S(96), S(top), S(208), S(208));
            status.SetBounds(S(16), S(top + 208), S(368), S(40));
            detail.SetBounds(S(20), S(top + 252), S(360), S(44));
            notice.SetBounds(S(24), S(308), S(352), S(80));
            noticeText.SetBounds(S(20), S(8), S(320), S(64));
            action.SetBounds(S(20), S(396), S(360), S(56));
            footerLeft.SetBounds(S(40), S(480), S(200), S(24));
            footerRight.SetBounds(S(240), S(480), S(136), S(24));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            using (Brush line = new SolidBrush(look.Line)) g.FillRectangle(line, S(24), S(468), S(352), Math.Max(1, S(1)));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (Brush dot = new SolidBrush(dotColor)) g.FillEllipse(dot, S(26), S(488), S(8), S(8));
        }
    }

    // ------------------------------------------------------------------ start

    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            string command = args.Length == 0 ? "" : args[0].ToLowerInvariant();
            if (command != "" && command != "--startup")
                return RunCommand(command, args);

            bool hidden = command == "--startup";
            bool first;
            using (Mutex single = new Mutex(true, @"Local\FanLights.App", out first))
            using (EventWaitHandle show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\FanLights.Show"))
            {
                if (!first)
                {
                    if (!hidden) show.Set(); // ask the running copy to open its window
                    return 0;
                }
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException); // see OnWindowError
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm(hidden, show));
                GC.KeepAlive(single);
            }
            return 0;
        }

        /// <summary>Command line for testing. Results go to the log and to redirected output.</summary>
        private static int RunCommand(string command, string[] args)
        {
            try
            {
                switch (command)
                {
                    case "--info":
                        ControllerInfo info = null;
                        Controller.Use(delegate(Controller c) { info = c.QueryInfo(); });
                        Print("INFO product=\"" + info.Product + "\" flags=0x" + info.Flags.ToString("X2")
                            + " canSave=" + ((info.Flags & Protocol.FlagSave) != 0)
                            + " lampArray=" + ((info.Flags & Protocol.FlagLampArray) != 0) + " attempts=" + info.Attempts);
                        Print("INFO raw " + Text.Hex(info.Raw));
                        return 0;

                    case "--on":
                    case "--off":
                        Lights.Choose(command == "--on");
                        Print("OK " + command);
                        return 0;

                    case "--dry-run": // --dry-run on|off [flags]; never opens the controller
                        string which = args.Length > 1 ? args[1].ToLowerInvariant() : "";
                        if (which != "on" && which != "off")
                            throw new ArgumentException("Use --dry-run on or --dry-run off.");
                        int flags = args.Length > 2 ? Convert.ToInt32(args[2], 16) : 3;
                        Print("DRY RUN " + which + ", flags=0x" + flags.ToString("X2") + ", nothing sent");
                        foreach (Packet p in Protocol.Lights(which == "on", flags, true))
                            Print("  " + Text.Hex(p.Data) + "  wait " + p.DelayMs + " ms  " + p.Name);
                        return 0;

                    default:
                        throw new ArgumentException("Unknown option " + command);
                }
            }
            catch (Exception ex)
            {
                Print("ERROR " + command + ": " + ex.Message);
                return 1;
            }
        }

        private static void Print(string line)
        {
            Store.Log(line);
            Console.WriteLine(line);
        }
    }
}
