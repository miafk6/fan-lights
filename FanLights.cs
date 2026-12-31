// Fan Lights - turns the RGB lights of coolers and case fans on or off and keeps them off.
// C# 5 / .NET Framework 4.x. Build with build.cmd. No administrator rights needed.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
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

    /// <summary>Lets only one copy of this app talk to the lights at a time.</summary>
    internal static class Gate
    {
        public static void Run(Action action)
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
                    action();
                }
                finally
                {
                    if (owned) gate.ReleaseMutex();
                }
            }
        }
    }

    /// <summary>This PC does not have the controller at all.</summary>
    internal sealed class ControllerMissingException : IOException
    {
        public ControllerMissingException(string message) : base(message) { }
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
            Gate.Run(delegate
            {
                using (Controller c = Open())
                    action(c);
            });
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
            bool seen = false;
            try
            {
                Native.InterfaceData item = new Native.InterfaceData();
                item.Size = Marshal.SizeOf(typeof(Native.InterfaceData));
                for (int i = 0; Native.SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hid, i, ref item); i++)
                {
                    string path = GetPath(set, ref item);
                    if (path == null || path.IndexOf("vid_048d&pid_5711", StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    seen = true;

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

            if (!seen)
                throw new ControllerMissingException("The Gigabyte lighting controller (USB 048D:5711) was not found.");
            throw new IOException("The Gigabyte lighting controller (USB 048D:5711) could not be opened."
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

    // --------------------------------------------------------------- backends

    /// <summary>No lights that this app can switch. Nothing on the PC may be changed in that case.</summary>
    internal sealed class NoLightsException : IOException
    {
        public NoLightsException(string message) : base(message) { }
    }

    /// <summary>One or more devices did not switch.</summary>
    internal sealed class LightsFailedException : IOException
    {
        public LightsFailedException(string message) : base(message) { }
    }

    /// <summary>A way to reach the lights.</summary>
    internal abstract class Backend
    {
        private static readonly OpenRgbBackend OpenRgb = new OpenRgbBackend();
        private static volatile bool directSeen;

        /// <summary>True once the Gigabyte controller was found; OpenRGB is then never used.</summary>
        public static bool IsDirect { get { return directSeen; } }

        /// <summary>The Gigabyte controller if this PC has it, otherwise OpenRGB. Only looks, never switches.</summary>
        public static Backend Find()
        {
            try
            {
                Controller.CheckPresent();
                directSeen = true;
            }
            catch (ControllerMissingException)
            {
                if (directSeen) throw;
                OpenRgb.CheckPresent();
                return OpenRgb;
            }
            return new DirectBackend();
        }

        public abstract string Description { get; }
        public abstract void CheckPresent();
        public abstract string Details();

        /// <summary>Throws unless every device was switched. Settings that outlast a power cut are only
        /// written for a click by the user.</summary>
        public abstract void Set(bool on, bool byUser);
    }

    internal sealed class DirectBackend : Backend
    {
        public override string Description { get { return "Gigabyte motherboard lighting"; } }

        public override void CheckPresent()
        {
            Controller.CheckPresent();
        }

        public override void Set(bool on, bool byUser)
        {
            Controller.Use(delegate(Controller c) { c.SetLights(on, byUser); });
        }

        public override string Details()
        {
            ControllerInfo info = null;
            Controller.Use(delegate(Controller c) { info = c.QueryInfo(); });
            return "INFO product=\"" + info.Product + "\" flags=0x" + info.Flags.ToString("X2")
                + " canSave=" + ((info.Flags & Protocol.FlagSave) != 0)
                + " lampArray=" + ((info.Flags & Protocol.FlagLampArray) != 0) + " attempts=" + info.Attempts
                + "\r\nINFO raw " + Text.Hex(info.Raw);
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

        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();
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
            WriteFile(StateFile, on ? "on" : "off");
        }

        /// <summary>Replaces a file in one step, so that a crash cannot leave half of it.</summary>
        public static void WriteFile(string path, string text)
        {
            Directory.CreateDirectory(Folder);
            string temp = path + ".tmp";
            File.WriteAllText(temp, text);
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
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
            Backend.Find();
            Store.Save(on);
            Send(on);
        }

        /// <summary>Sends the user's choice; on the Gigabyte controller it is also saved in the controller.</summary>
        public static void Send(bool on)
        {
            Backend lights = Backend.Find();
            Gate.Run(delegate { lights.Set(on, true); });
            Store.Log("Lights turned " + (on ? "ON" : "OFF") + " by user.");
        }

        /// <summary>
        /// Everything a click needs before the lights can be switched. Changes nothing and throws if
        /// this PC has no lights it can switch. Also throws if the choice cannot be saved, because it
        /// would then not last. Returns lesser problems, or null.
        /// </summary>
        public static string Prepare(bool on)
        {
            Backend.Find();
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
            Backend lights = Backend.Find();
            Gate.Run(delegate
            {
                // Checked while holding the gate, so it cannot undo a newer ON.
                if (Store.WantsOff()) lights.Set(false, false);
            });
        }

        private static void Try(List<string> problems, string what, Action action)
        {
            try { action(); }
            catch (Exception ex) { problems.Add(what + ": " + ex.Message); }
        }
    }

    // --------------------------------------------------------------------- UI

    internal sealed class MainForm : Form
    {
        // Seconds between tries after start or resume: 0, 5, 15, 30, 60, then every 60.
        private static readonly int[] Gaps = { 5, 10, 15, 30, 60 };
        private const int AskUserAfterSeconds = 15;

        private readonly Button toggle = new Button();
        private readonly Label message = new Label();
        private readonly Label devices = new Label();
        private readonly NotifyIcon tray = new NotifyIcon();
        private readonly MenuItem onItem;
        private readonly MenuItem offItem;
        private readonly Icon onIcon = MakeIcon(Color.Gold);
        private readonly Icon offIcon = MakeIcon(Color.DimGray);
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        private readonly System.Windows.Forms.Timer waitTimer = new System.Windows.Forms.Timer();
        private readonly RegisteredWaitHandle showWait;

        private int step;
        private bool busy;         // a worker is using the controller or the settings
        private bool resend;
        private bool toldFailure;  // the user was told that keeping OFF does not work
        private bool wantsOff;
        private bool offConfirmed;
        private bool conflict;     // OFF is wanted, but SignalRGB is running
        private bool chosenOn;     // the last choice clicked
        private bool failedOn;     // which choice the current error is about
        private bool waiting;      // a choice was clicked, SignalRGB has not exited yet
        private bool closing;      // Windows is still asking SignalRGB to exit
        private bool askedUser;
        private DateTime waitStart;
        private int goneChecks;
        private string error;
        private bool canShow;
        private bool exiting;

        public MainForm(bool hidden, EventWaitHandle showSignal)
        {
            canShow = !hidden;

            Text = "Fan Lights";
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(340, 290);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 9F);

            toggle.SetBounds(20, 20, 300, 120);
            toggle.Font = new Font("Segoe UI", 16F, FontStyle.Bold);
            toggle.FlatStyle = FlatStyle.Flat;
            toggle.Click += delegate { Choose(NextChoice()); };
            message.SetBounds(20, 148, 300, 74);
            message.TextAlign = ContentAlignment.TopCenter;
            Controls.Add(toggle);
            message.AutoEllipsis = true;
            Controls.Add(message);
            devices.SetBounds(20, 226, 300, 56);
            devices.TextAlign = ContentAlignment.TopCenter;
            devices.ForeColor = SystemColors.GrayText;
            devices.AutoEllipsis = true;
            devices.Text = "Looking for lights...";
            Controls.Add(devices);

            onItem = new MenuItem("Turn on", delegate { Choose(true); });
            offItem = new MenuItem("Turn off", delegate { Choose(false); });
            MenuItem open = new MenuItem("Open", delegate { ShowWindow(); });
            open.DefaultItem = true;
            tray.ContextMenu = new ContextMenu(new MenuItem[] {
                onItem, offItem, new MenuItem("-"), open, new MenuItem("Exit", delegate { ExitApp(); }) });
            tray.DoubleClick += delegate { ShowWindow(); };

            IntPtr created = Handle; // needed for BeginInvoke while the window is still hidden
            ReadState();
            RefreshView();
            tray.Visible = true;

            timer.Tick += delegate { NextTry(); };
            waitTimer.Interval = 1000;
            waitTimer.Tick += delegate { CheckSignalRgbGone(); };
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            showWait = ThreadPool.RegisterWaitForSingleObject(showSignal,
                delegate { Post(ShowWindow); }, null, Timeout.Infinite, false);
            RestartSchedule();
            LookForLights();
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
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            showWait.Unregister(null);
            tray.Visible = false;
            tray.Dispose();
            base.OnFormClosed(e);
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
            LookForLights();
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume) Post(RestartSchedule);
        }

        private void Post(Action action)
        {
            try { BeginInvoke(action); }
            catch (InvalidOperationException) { } // window is closing
        }

        /// <summary>Shows which lights a click will switch. Only reads.</summary>
        private void LookForLights()
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                string text;
                try { text = Backend.Find().Description; }
                catch (Exception ex) { text = ex.Message.Replace("\r\n\r\n", " "); }
                Post(delegate { devices.Text = text; });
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
            int gap = Gaps[Math.Min(step, Gaps.Length - 1)];
            // OpenRGB may be started later than this app, so look for it more often until it is there.
            if (error != null && !Backend.IsDirect) gap = Math.Min(gap, 15);
            timer.Interval = gap * 1000;
            step++;
            timer.Start();
        }

        private void ReadState()
        {
            try
            {
                bool off = Store.WantsOff();
                if (off != wantsOff) { offConfirmed = false; error = null; }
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
            offConfirmed = false;
            if (!before)
                tray.ShowBalloonTip(5000, "Fan Lights", "SignalRGB is running and may turn the lights on.", ToolTipIcon.Info);
        }

        // ---- user choices

        private bool NextChoice()
        {
            if (error != null) return failedOn; // try the same thing again
            return wantsOff && !conflict;
        }

        private void Choose(bool on)
        {
            if (busy || closing || (waiting && on == chosenOn)) return;
            StopWaiting();
            chosenOn = on;
            busy = true;
            RefreshView();
            ThreadPool.QueueUserWorkItem(delegate
            {
                string failure = null, problems = null;
                try { problems = Lights.Prepare(on); }
                catch (Exception ex) { failure = ex.Message; }
                Post(delegate
                {
                    if (failure != null) { Finished(true, failure); return; }
                    busy = false;
                    wantsOff = !on;
                    offConfirmed = false;
                    conflict = false;
                    error = null;
                    if (SignalRgb.IsRunning()) WaitForSignalRgb();
                    else SendChoice();
                    if (problems != null) Warn(problems);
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
            RefreshView();
            Warn("SignalRGB is still running. Please right-click its icon near the clock and quit it.\r\n\r\n"
                + "The lights will turn " + (chosenOn ? "on" : "off") + " as soon as it has closed.");
        }

        /// <summary>Does the work off the UI thread, then shows the real result.</summary>
        private void Run(bool byUser, Action work)
        {
            busy = true;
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
            busy = false;
            error = null;
            ReadState();
            CheckConflict();
            if (failure != null) { error = failure; failedOn = byUser && chosenOn; }
            offConfirmed = wantsOff && failure == null && !conflict;
            RefreshView();

            if (failure != null && failure != previous) Store.Log("ERROR: " + failure);
            if (failure == null && previous != null) Store.Log("Controller is working again.");
            if (resend) { resend = false; Reapply(); }

            if (failure != null && byUser)
                MessageBox.Show(failure, "Fan Lights", MessageBoxButtons.OK, MessageBoxIcon.Error);
            // OpenRGB gets about a minute to start before the user is bothered.
            else if (failure != null && !toldFailure && (Backend.IsDirect || step >= Gaps.Length))
            {
                toldFailure = true;
                tray.ShowBalloonTip(5000, "Fan Lights", "The lights may still be on. " + failure, ToolTipIcon.Warning);
            }
            if (failure == null)
            {
                toldFailure = false;
                if (previous != null && !Backend.IsDirect)
                {
                    // OpenRGB just appeared and may still be finding devices or loading a profile.
                    step = 0;
                    ScheduleNext();
                }
            }
            if (!Backend.IsDirect) LookForLights();
        }

        private void Warn(string text)
        {
            Store.Log("WARNING: " + text.Replace("\r\n", " "));
            MessageBox.Show(text, "Fan Lights", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        // ---- display

        private void RefreshView()
        {
            string title, text;
            if (waiting)
            {
                title = "Waiting for SignalRGB to close";
                text = askedUser
                    ? "Please right-click the SignalRGB icon near the clock and quit it. The lights turn " + (chosenOn ? "on" : "off") + " after that."
                    : "SignalRGB controls the same lights, so it has to close first.";
            }
            else if (error != null)
            {
                title = (failedOn ? "ON" : "OFF") + " failed - retry";
                text = error;
            }
            else if (conflict)
            {
                title = "SignalRGB is running";
                text = "It may turn the lights on. Click to close it and turn the lights off.";
            }
            else if (wantsOff)
            {
                title = offConfirmed ? "Lights are OFF" : "Turning OFF...";
                text = "Click to turn the lights on. They stay off until you do.";
            }
            else if (!Store.HasChoice())
            {
                title = "Turn lights OFF"; // nothing chosen yet, and the app cannot see the lights
                text = "Click to turn the lights off and keep them off.";
            }
            else
            {
                title = "Lights are ON";
                text = "Click to turn the lights off.";
            }

            bool dark = wantsOff && offConfirmed;
            toggle.Text = busy && !dark ? "Please wait..." : title;
            toggle.Enabled = !waiting && (!busy || dark);
            toggle.BackColor = dark ? Color.FromArgb(60, 60, 60) : Color.Gold;
            toggle.ForeColor = dark ? Color.White : Color.Black;
            onItem.Enabled = !busy && !closing;
            offItem.Enabled = !busy && !closing;

            message.Text = text;
            message.ForeColor = error != null && !waiting ? Color.Firebrick : SystemColors.ControlText;
            Icon = tray.Icon = dark ? offIcon : onIcon;
            tray.Text = "Fan Lights - " + title;
        }

        private static Icon MakeIcon(Color colour)
        {
            using (Bitmap b = new Bitmap(32, 32))
            {
                using (Graphics g = Graphics.FromImage(b))
                using (Brush fill = new SolidBrush(colour))
                using (Pen edge = new Pen(Color.Black, 2))
                {
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    g.FillEllipse(fill, 3, 3, 26, 26);
                    g.DrawEllipse(edge, 3, 3, 26, 26);
                    g.FillEllipse(Brushes.Black, 12, 12, 8, 8);
                }
                return Icon.FromHandle(b.GetHicon()); // two icons, kept for the life of the app
            }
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
                Native.SetProcessDPIAware();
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
                        foreach (string line in Backend.Find().Details().Split(new string[] { "\r\n" }, StringSplitOptions.None))
                            Print(line);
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
