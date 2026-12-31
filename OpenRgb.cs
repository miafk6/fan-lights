// Switches lights through a separately installed OpenRGB, using its network SDK (TCP on this PC only).
// Written from the public protocol description; contains no OpenRGB code.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace FanLights
{
    // ------------------------------------------------------------------ model

    internal sealed class RgbMode
    {
        public const uint HasBrightness = 1 << 4;
        public const uint HasPerLedColor = 1 << 5;
        public const uint HasOwnColors = 1 << 6;
        public const uint SavesAutomatically = 1 << 9;

        public const uint ColorsPerLed = 1;
        public const uint ColorsOwn = 2;

        public string Name;
        public byte[] RawName; // echoed back exactly as received
        public int Value;
        public uint Flags, SpeedMin, SpeedMax, BrightnessMin, BrightnessMax, ColorsMin, ColorsMax;
        public uint Speed, Brightness, Direction, ColorMode;
        public uint[] Colors;

        public bool Has(uint flag)
        {
            return (Flags & flag) != 0;
        }

        public RgbMode Clone()
        {
            RgbMode copy = (RgbMode)MemberwiseClone();
            copy.Colors = (uint[])Colors.Clone();
            return copy;
        }
    }

    internal sealed class RgbDevice
    {
        public uint Index;
        public int Type;
        public string Name;
        public string Location;
        public int ActiveMode;
        public List<RgbMode> Modes = new List<RgbMode>();
        public uint[] Colors; // one per LED
        public bool HasEmptyHeader; // a header whose LED count is set to 0 in OpenRGB

        public RgbMode Active
        {
            get { return ActiveMode >= 0 && ActiveMode < Modes.Count ? Modes[ActiveMode] : null; }
        }

        /// <summary>Motherboard, cooler, LED strip and case. RAM, graphics cards, keyboards etc. are left alone.</summary>
        public static bool IsWanted(int type)
        {
            return type == 0 || type == 3 || type == 4 || type == 15;
        }

        public bool SameAs(RgbDevice other)
        {
            return Type == other.Type && Name == other.Name && Location == other.Location;
        }
    }

    /// <summary>A mode to select, plus LED colours when the mode takes them per LED.</summary>
    internal sealed class RgbChange
    {
        public int ModeIndex;
        public RgbMode Mode;
        public uint[] LedColors; // null = not sent

        public bool IsDoneOn(RgbDevice d)
        {
            if (d.ActiveMode != ModeIndex || d.Active == null) return false;
            if (LedColors != null) return Same(d.Colors, LedColors);
            return Mode.ColorMode != RgbMode.ColorsOwn || Same(d.Active.Colors, Mode.Colors);
        }

        private static bool Same(uint[] a, uint[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if ((a[i] & 0xFFFFFF) != (b[i] & 0xFFFFFF)) return false;
            return true;
        }
    }

    // --------------------------------------------------------- choosing modes

    internal static class RgbPlan
    {
        private const uint Black = 0, White = 0xFFFFFF;

        /// <summary>Returns null if the device has no mode that can be made dark.</summary>
        public static RgbChange Off(RgbDevice d)
        {
            int off = FindExact(d, "Off");
            if (off >= 0) return new RgbChange { ModeIndex = off, Mode = d.Modes[off].Clone() };
            return OneColor(d, Black);
        }

        /// <summary>The fallback for ON when there is no earlier lighting to go back to.</summary>
        public static RgbChange DefaultOn(RgbDevice d)
        {
            int cycle = FindExact(d, "Color Cycle");
            if (cycle < 0) cycle = FindExact(d, "Spectrum Cycle");
            if (cycle < 0) cycle = FindExact(d, "Rainbow");
            foreach (string word in new string[] { "cycle", "rainbow", "spectrum" })
                for (int i = 0; cycle < 0 && i < d.Modes.Count; i++)
                    if (d.Modes[i].Name.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0) cycle = i;
            if (cycle < 0) return OneColor(d, White);

            RgbMode m = d.Modes[cycle].Clone();
            if (m.Has(RgbMode.HasBrightness)) m.Brightness = m.BrightnessMax;
            return new RgbChange { ModeIndex = cycle, Mode = m };
        }

        /// <summary>Goes back to saved lighting. Returns null if the device no longer has that mode.</summary>
        public static RgbChange Restore(RgbDevice d, SavedLighting saved)
        {
            int index = FindExact(d, saved.ModeName);
            if (index < 0) return null;
            RgbMode m = d.Modes[index].Clone();
            m.Speed = saved.Speed;
            m.Brightness = saved.Brightness;
            m.Direction = saved.Direction;
            m.ColorMode = saved.ColorMode;
            m.Colors = saved.ModeColors;
            RgbChange c = new RgbChange { ModeIndex = index, Mode = m };
            if (m.ColorMode == RgbMode.ColorsPerLed)
            {
                if (saved.LedColors.Length != d.Colors.Length) return null;
                if (d.Colors.Length > 0) c.LedColors = saved.LedColors;
            }
            return c;
        }

        /// <summary>
        /// True if this lighting shows nothing. OpenRGB also reports black when it does not know what
        /// a device is showing, so going back to such a state would leave the lights off.
        /// </summary>
        public static bool IsDark(RgbMode mode, uint[] ledColors)
        {
            if (mode.Name.Equals("Off", StringComparison.OrdinalIgnoreCase)) return true;
            if (mode.ColorMode == RgbMode.ColorsPerLed) return AllBlack(ledColors);
            return mode.ColorMode == RgbMode.ColorsOwn && AllBlack(mode.Colors);
        }

        private static RgbChange OneColor(RgbDevice d, uint color)
        {
            foreach (string name in new string[] { "Static", "Custom", "Direct" })
            {
                int index = FindExact(d, name);
                if (index < 0) continue;
                RgbMode m = d.Modes[index].Clone();
                RgbChange c = new RgbChange { ModeIndex = index, Mode = m };

                if (m.Has(RgbMode.HasOwnColors) && m.ColorsMax > 0)
                {
                    // Keep the number of colours the device uses, within the range it allows.
                    uint count = Math.Min(Math.Max(Math.Max((uint)m.Colors.Length, m.ColorsMin), 1), m.ColorsMax);
                    if (count > ushort.MaxValue) continue;
                    m.ColorMode = RgbMode.ColorsOwn;
                    m.Colors = Fill((int)count, color);
                }
                else if (m.Has(RgbMode.HasPerLedColor) && d.Colors.Length > 0)
                {
                    m.ColorMode = RgbMode.ColorsPerLed;
                    c.LedColors = Fill(d.Colors.Length, color);
                }
                else continue;

                if (m.Has(RgbMode.HasBrightness)) m.Brightness = color == Black ? m.BrightnessMin : m.BrightnessMax;
                return c;
            }
            return null;
        }

        private static int FindExact(RgbDevice d, string name)
        {
            for (int i = 0; i < d.Modes.Count; i++)
                if (d.Modes[i].Name.Trim().Equals(name.Trim(), StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }

        private static uint[] Fill(int count, uint color)
        {
            uint[] result = new uint[count];
            for (int i = 0; i < count; i++) result[i] = color;
            return result;
        }

        private static bool AllBlack(uint[] colors)
        {
            foreach (uint c in colors)
                if ((c & 0xFFFFFF) != 0) return false;
            return true;
        }
    }

    // --------------------------------------------------------- saved lighting

    /// <summary>What a device was showing before it was turned off.</summary>
    internal sealed class SavedLighting
    {
        public int Type;
        public string Name, Location, ModeName;
        public uint Speed, Brightness, Direction, ColorMode;
        public uint[] ModeColors, LedColors;

        private static string FilePath
        {
            get { return Path.Combine(Store.Folder, "openrgb-lighting.txt"); }
        }

        public static SavedLighting From(RgbDevice d)
        {
            RgbMode m = d.Active;
            return new SavedLighting
            {
                Type = d.Type, Name = d.Name, Location = d.Location, ModeName = m.Name,
                Speed = m.Speed, Brightness = m.Brightness, Direction = m.Direction, ColorMode = m.ColorMode,
                ModeColors = (uint[])m.Colors.Clone(), LedColors = (uint[])d.Colors.Clone()
            };
        }

        public static SavedLighting Find(List<SavedLighting> all, RgbDevice d)
        {
            foreach (SavedLighting s in all)
                if (s.Type == d.Type && s.Name == d.Name && s.Location == d.Location) return s;
            return null;
        }

        public static List<SavedLighting> Load()
        {
            List<SavedLighting> all = new List<SavedLighting>();
            if (!File.Exists(FilePath)) return all;
            foreach (string line in File.ReadAllLines(FilePath))
            {
                string[] f = line.Split('\t');
                if (f.Length != 10) continue;
                try
                {
                    all.Add(new SavedLighting
                    {
                        Type = int.Parse(f[0], CultureInfo.InvariantCulture),
                        Name = Decode(f[1]), Location = Decode(f[2]), ModeName = Decode(f[3]),
                        Speed = Number(f[4]), Brightness = Number(f[5]), Direction = Number(f[6]), ColorMode = Number(f[7]),
                        ModeColors = Numbers(f[8]), LedColors = Numbers(f[9])
                    });
                }
                catch (FormatException) { }   // a damaged line only loses that device's old lighting
                catch (OverflowException) { }
            }
            return all;
        }

        public static void Save(List<SavedLighting> all)
        {
            List<string> lines = new List<string>();
            foreach (SavedLighting s in all)
                lines.Add(string.Join("\t", new string[] {
                    s.Type.ToString(CultureInfo.InvariantCulture), Encode(s.Name), Encode(s.Location), Encode(s.ModeName),
                    Hex(s.Speed), Hex(s.Brightness), Hex(s.Direction), Hex(s.ColorMode), Hex(s.ModeColors), Hex(s.LedColors) }));
            Store.WriteFile(FilePath, string.Join("\r\n", lines.ToArray()));
        }

        private static string Encode(string s) { return Convert.ToBase64String(Encoding.UTF8.GetBytes(s)); }
        private static string Decode(string s) { return Encoding.UTF8.GetString(Convert.FromBase64String(s)); }
        private static string Hex(uint n) { return n.ToString("X", CultureInfo.InvariantCulture); }
        private static uint Number(string s) { return uint.Parse(s, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture); }
        private static string Hex(uint[] n) { return string.Join(",", Array.ConvertAll<uint, string>(n, Hex)); }

        private static uint[] Numbers(string s)
        {
            return s.Length == 0 ? new uint[0] : Array.ConvertAll<string, uint>(s.Split(','), Number);
        }
    }

    // --------------------------------------------------------------- protocol

    /// <summary>The device list changed on the server, so device numbers can no longer be trusted.</summary>
    internal sealed class DeviceListChangedException : IOException
    {
        public DeviceListChangedException() : base("OpenRGB's device list keeps changing. Please try again.") { }
    }

    /// <summary>Reads little-endian values and refuses to read past the end.</summary>
    internal sealed class PacketReader
    {
        private readonly byte[] data;
        private int at;

        public PacketReader(byte[] data) { this.data = data; }

        public int Left { get { return data.Length - at; } }

        public byte[] Bytes(long count)
        {
            if (count < 0 || count > Left) throw new InvalidDataException("OpenRGB sent incomplete data.");
            byte[] result = new byte[count];
            Array.Copy(data, at, result, 0, (int)count);
            at += (int)count;
            return result;
        }

        public ushort Short() { return BitConverter.ToUInt16(Bytes(2), 0); }
        public uint UInt() { return BitConverter.ToUInt32(Bytes(4), 0); }
        public int Int() { return BitConverter.ToInt32(Bytes(4), 0); }

        public uint[] Colors()
        {
            byte[] raw = Bytes(Short() * 4L);
            uint[] result = new uint[raw.Length / 4];
            for (int i = 0; i < result.Length; i++) result[i] = BitConverter.ToUInt32(raw, i * 4);
            return result;
        }

        public byte[] RawText() { return Bytes(Short()); }
        public string String() { return Clean(RawText()); }

        public static string Clean(byte[] raw)
        {
            StringBuilder s = new StringBuilder();
            foreach (char c in Encoding.UTF8.GetString(raw))
            {
                if (c == '\0') break;
                if (!char.IsControl(c)) s.Append(c);
            }
            return s.ToString();
        }
    }

    /// <summary>One connection to the OpenRGB server on this PC.</summary>
    internal sealed class OpenRgbClient : IDisposable
    {
        private const int Port = 6742;
        private const uint MaxProtocol = 3;
        private const int MaxPacket = 4 * 1024 * 1024;
        private const int MaxDevices = 1024;
        private const int ConnectMs = 3000, ReplyMs = 5000, VersionReplyMs = 1500;

        private const uint GetCount = 0, GetDevice = 1, GetVersion = 40, SetName = 50, ListUpdated = 100;
        private const uint UpdateLeds = 1050, UpdateMode = 1101;

        private readonly TcpClient tcp = new TcpClient(AddressFamily.InterNetwork);
        private readonly NetworkStream stream;
        private readonly uint protocol;
        private bool listChanged;

        public uint ProtocolVersion { get { return protocol; } }

        public OpenRgbClient()
        {
            try
            {
                IAsyncResult connecting = tcp.BeginConnect(IPAddress.Loopback, Port, null, null);
                if (!connecting.AsyncWaitHandle.WaitOne(ConnectMs)) throw new SocketException((int)SocketError.TimedOut);
                tcp.EndConnect(connecting);
                tcp.NoDelay = true;
                stream = tcp.GetStream();
                stream.WriteTimeout = ReplyMs;

                Send(0, GetVersion, BitConverter.GetBytes(MaxProtocol));
                byte[] reply = Receive(0, GetVersion, VersionReplyMs);
                // Servers from before versions existed do not answer.
                if (reply != null) protocol = Math.Min(new PacketReader(reply).UInt(), MaxProtocol);
                Send(0, SetName, Encoding.ASCII.GetBytes("Fan Lights\0"));
            }
            catch
            {
                tcp.Close();
                throw;
            }
        }

        public void Dispose()
        {
            tcp.Close();
        }

        /// <summary>Reads the wanted devices. Unreadable ones are added to problems.</summary>
        public List<RgbDevice> ReadDevices(List<string> problems)
        {
            listChanged = false;
            uint count = new PacketReader(Ask(0, GetCount, new byte[0])).UInt();
            if (count > MaxDevices) throw new InvalidDataException("OpenRGB sent an impossible number of devices.");

            List<RgbDevice> devices = new List<RgbDevice>();
            for (uint i = 0; i < count; i++)
            {
                byte[] data = AskDevice(i);
                try
                {
                    RgbDevice d = Parse(i, data);
                    if (RgbDevice.IsWanted(d.Type)) devices.Add(d);
                }
                catch (InvalidDataException ex)
                {
                    // Trouble with a keyboard, for example, must not stop the fans from being switched.
                    if (data.Length < 8 || RgbDevice.IsWanted(BitConverter.ToInt32(data, 4)))
                        problems.Add("Device " + (i + 1) + ": " + ex.Message);
                }
            }
            return devices;
        }

        /// <summary>Sends a change and waits until the server shows it. Returns false if it never does.</summary>
        public bool Apply(RgbDevice d, RgbChange c)
        {
            Reread(d);
            Send(d.Index, UpdateMode, ModePacket(c));
            if (c.LedColors != null)
            {
                Reread(d);
                Send(d.Index, UpdateLeds, LedPacket(c.LedColors));
            }

            // These protocol versions have no acknowledgement, so the device is read back instead.
            Stopwatch clock = Stopwatch.StartNew();
            while (true)
            {
                if (c.IsDoneOn(Reread(d))) return true;
                if (clock.ElapsedMilliseconds > 3000) return false;
                Thread.Sleep(150);
            }
        }

        /// <summary>
        /// Reads a device again and checks that its number still belongs to it. Done right before every
        /// write, because numbers shift when devices come and go and a write could hit another device.
        /// </summary>
        private RgbDevice Reread(RgbDevice d)
        {
            RgbDevice now = Parse(d.Index, AskDevice(d.Index));
            if (!now.SameAs(d)) throw new DeviceListChangedException();
            return now;
        }

        // ---- packets

        private byte[] ModePacket(RgbChange c)
        {
            RgbMode m = c.Mode;
            MemoryStream body = new MemoryStream();
            BinaryWriter w = new BinaryWriter(body); // little-endian
            w.Write(0u); // total size, filled in below
            w.Write(c.ModeIndex);
            w.Write((ushort)m.RawName.Length);
            w.Write(m.RawName);
            w.Write(m.Value);
            w.Write(m.Flags);
            w.Write(m.SpeedMin);
            w.Write(m.SpeedMax);
            if (protocol >= 3) { w.Write(m.BrightnessMin); w.Write(m.BrightnessMax); }
            w.Write(m.ColorsMin);
            w.Write(m.ColorsMax);
            w.Write(m.Speed);
            if (protocol >= 3) w.Write(m.Brightness);
            w.Write(m.Direction);
            w.Write(m.ColorMode);
            WriteColors(w, m.Colors);
            return WithSize(body);
        }

        private static byte[] LedPacket(uint[] colors)
        {
            MemoryStream body = new MemoryStream();
            BinaryWriter w = new BinaryWriter(body);
            w.Write(0u);
            WriteColors(w, colors);
            return WithSize(body);
        }

        private static void WriteColors(BinaryWriter w, uint[] colors)
        {
            w.Write((ushort)colors.Length);
            foreach (uint c in colors) w.Write(c);
        }

        private static byte[] WithSize(MemoryStream body)
        {
            byte[] data = body.ToArray();
            BitConverter.GetBytes((uint)data.Length).CopyTo(data, 0);
            return data;
        }

        private RgbDevice Parse(uint index, byte[] data)
        {
            PacketReader r = new PacketReader(data);
            if (r.UInt() != data.Length) throw new InvalidDataException("OpenRGB sent data with a wrong length.");

            RgbDevice d = new RgbDevice();
            d.Index = index;
            d.Type = r.Int();
            d.Name = r.String();
            if (protocol >= 1) r.String(); // vendor
            r.String(); // description
            r.String(); // version
            r.String(); // serial
            d.Location = r.String();

            int modes = r.Short();
            d.ActiveMode = r.Int();
            for (int i = 0; i < modes; i++)
            {
                RgbMode m = new RgbMode();
                m.RawName = r.RawText();
                m.Name = PacketReader.Clean(m.RawName);
                m.Value = r.Int();
                m.Flags = r.UInt();
                m.SpeedMin = r.UInt();
                m.SpeedMax = r.UInt();
                if (protocol >= 3) { m.BrightnessMin = r.UInt(); m.BrightnessMax = r.UInt(); }
                m.ColorsMin = r.UInt();
                m.ColorsMax = r.UInt();
                m.Speed = r.UInt();
                if (protocol >= 3) m.Brightness = r.UInt();
                m.Direction = r.UInt();
                m.ColorMode = r.UInt();
                m.Colors = r.Colors();
                d.Modes.Add(m);
            }

            int zones = r.Short();
            for (int i = 0; i < zones; i++)
            {
                r.String();
                r.Int(); // type
                r.UInt(); // smallest size
                uint largest = r.UInt();
                uint leds = r.UInt();
                r.Bytes(r.Short()); // matrix map
                if (leds == 0 && largest > 0) d.HasEmptyHeader = true;
            }

            int ledCount = r.Short();
            for (int i = 0; i < ledCount; i++) { r.String(); r.UInt(); }
            d.Colors = r.Colors();
            if (r.Left != 0) throw new InvalidDataException("OpenRGB sent data in an unknown layout.");
            return d;
        }

        // ---- transport

        private byte[] AskDevice(uint index)
        {
            return Ask(index, GetDevice, protocol == 0 ? new byte[0] : BitConverter.GetBytes(protocol));
        }

        private byte[] Ask(uint device, uint id, byte[] data)
        {
            Send(device, id, data);
            byte[] reply = Receive(device, id, ReplyMs);
            if (reply == null) throw new IOException("OpenRGB did not answer in time.");
            if (listChanged) throw new DeviceListChangedException();
            return reply;
        }

        private void Send(uint device, uint id, byte[] data)
        {
            byte[] packet = new byte[16 + data.Length];
            Encoding.ASCII.GetBytes("ORGB").CopyTo(packet, 0);
            BitConverter.GetBytes(device).CopyTo(packet, 4);
            BitConverter.GetBytes(id).CopyTo(packet, 8);
            BitConverter.GetBytes((uint)data.Length).CopyTo(packet, 12);
            data.CopyTo(packet, 16);
            stream.Write(packet, 0, packet.Length);
        }

        /// <summary>Waits for one kind of reply; notices others on the way. Null if it does not come in time.</summary>
        private byte[] Receive(uint device, uint id, int timeoutMs)
        {
            Stopwatch clock = Stopwatch.StartNew();
            while (true)
            {
                byte[] header = Read(16, timeoutMs, clock, true);
                if (header == null) return null;
                uint gotDevice, gotId;
                byte[] body = ReadBody(header, clock, out gotDevice, out gotId);
                if (gotId == id && gotDevice == device) return body;
                Notice(gotId);
            }
        }

        private void Notice(uint id)
        {
            if (id == ListUpdated) listChanged = true;
            // A version reply after we stopped waiting for it means the versions no longer agree.
            if (id == GetVersion) throw new IOException("OpenRGB answered too slowly. Please try again.");
        }

        private byte[] ReadBody(byte[] header, Stopwatch clock, out uint device, out uint id)
        {
            if (Encoding.ASCII.GetString(header, 0, 4) != "ORGB")
                throw new IOException("The program on port " + Port + " is not OpenRGB.");
            device = BitConverter.ToUInt32(header, 4);
            id = BitConverter.ToUInt32(header, 8);
            uint size = BitConverter.ToUInt32(header, 12);
            if (size > MaxPacket) throw new IOException("OpenRGB sent a packet with an impossible size.");
            return Read((int)size, ReplyMs, clock, false);
        }

        private byte[] Read(int count, int timeoutMs, Stopwatch clock, bool mayTimeOut)
        {
            byte[] buffer = new byte[count];
            int have = 0;
            while (have < count)
            {
                // Checked first, so that a server sending endless other packets cannot keep us here.
                int left = timeoutMs - (int)clock.ElapsedMilliseconds;
                if (left <= 0 || !tcp.Client.Poll(left * 1000, SelectMode.SelectRead))
                {
                    if (mayTimeOut && have == 0) return null;
                    throw new IOException("OpenRGB stopped answering.");
                }
                int got = stream.Read(buffer, have, count - have);
                if (got == 0) throw new IOException("OpenRGB closed the connection.");
                have += got;
            }
            return buffer;
        }
    }

    // ---------------------------------------------------------------- backend

    internal sealed class OpenRgbBackend : Backend
    {
        private const string HowTo = "To use this app with other lighting hardware, install OpenRGB from openrgb.org, "
            + "open it and start its server on the \"SDK Server\" tab.";

        private static readonly string[] NoDevices = new string[0];
        private string[] names = NoDevices;

        public override string Description
        {
            get { return "Through OpenRGB: " + string.Join(", ", names); }
        }

        /// <summary>Only reads. Throws if there is no server or nothing this app would switch.</summary>
        public override void CheckPresent()
        {
            using (OpenRgbClient client = Connect())
                WithStableList(client, delegate(List<RgbDevice> devices, List<string> problems) { });
        }

        public override void Set(bool on, bool byUser)
        {
            using (OpenRgbClient client = Connect())
                WithStableList(client, delegate(List<RgbDevice> devices, List<string> problems)
                {
                    List<SavedLighting> saved = SavedLighting.Load();
                    if (!on) Remember(devices, saved);
                    for (int i = 0; i < devices.Count; i++)
                    {
                        RgbDevice d = devices[i];
                        try
                        {
                            if (Switch(client, d, on, byUser, saved)) continue;
                            problems.Add(d.Name + ": OpenRGB did not carry out the change.");
                        }
                        catch (DeviceListChangedException) { throw; }
                        catch (InvalidDataException ex) { problems.Add(d.Name + ": " + ex.Message); }
                        catch (IOException ex)
                        {
                            // The connection is gone, so the devices after this one were not switched either.
                            for (; i < devices.Count; i++) problems.Add(devices[i].Name + ": " + ex.Message);
                        }
                    }
                    if (problems.Count > 0)
                        throw new LightsFailedException("Not switched " + (on ? "on" : "off") + ":\r\n"
                            + string.Join("\r\n", problems.ToArray()));
                });
        }

        public override string Details()
        {
            StringBuilder text = new StringBuilder();
            using (OpenRgbClient client = Connect())
                WithStableList(client, delegate(List<RgbDevice> devices, List<string> problems)
                {
                    text.Length = 0;
                    text.Append("OpenRGB, protocol " + client.ProtocolVersion);
                    foreach (RgbDevice d in devices)
                    {
                        RgbChange off = RgbPlan.Off(d);
                        text.Append("\r\n  " + d.Name + ": type " + d.Type + ", LEDs " + d.Colors.Length
                            + ", now \"" + (d.Active == null ? "?" : d.Active.Name) + "\", OFF uses "
                            + (off == null ? "nothing, cannot be turned off" : "\"" + off.Mode.Name + "\"")
                            + (d.HasEmptyHeader ? ", has a header set to 0 LEDs" : ""));
                    }
                    foreach (string p in problems) text.Append("\r\n  " + p);
                });
            return text.ToString();
        }

        private static bool Switch(OpenRgbClient client, RgbDevice d, bool on, bool byUser, List<SavedLighting> saved)
        {
            RgbChange change;
            if (!on)
            {
                change = RgbPlan.Off(d);
                if (change == null) throw new InvalidDataException("It has no mode that can be turned off.");
                // Some modes are written to the device's own memory each time. Do not wear it out by
                // repeating them every minute.
                if (!byUser && change.Mode.Has(RgbMode.SavesAutomatically) && change.IsDoneOn(d)) return true;
                return client.Apply(d, change);
            }

            SavedLighting before = SavedLighting.Find(saved, d);
            // Nothing saved and showing something: it is on already, perhaps restored a moment ago.
            if (before == null && d.Active != null && !RgbPlan.IsDark(d.Active, d.Colors)) return true;
            change = before == null ? null : RgbPlan.Restore(d, before);
            if (change == null) change = RgbPlan.DefaultOn(d);
            if (change == null) throw new InvalidDataException("It has no mode that can be turned on.");
            if (!client.Apply(d, change)) return false;
            // Lighting may be changed elsewhere from now on, so the next OFF saves it afresh.
            if (before != null)
            {
                saved.Remove(before);
                SavedLighting.Save(saved);
            }
            return true;
        }

        /// <summary>Saves what each device shows, unless it is saved already or shows nothing.</summary>
        private static void Remember(List<RgbDevice> devices, List<SavedLighting> saved)
        {
            bool added = false;
            foreach (RgbDevice d in devices)
            {
                if (d.Active == null || RgbPlan.IsDark(d.Active, d.Colors)) continue;
                if (SavedLighting.Find(saved, d) != null) continue;
                saved.Add(SavedLighting.From(d));
                added = true;
            }
            if (added) SavedLighting.Save(saved);
        }

        /// <summary>Runs work on the current device list, and again from the start if the list changes.</summary>
        private void WithStableList(OpenRgbClient client, Action<List<RgbDevice>, List<string>> work)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    List<string> problems = new List<string>();
                    List<RgbDevice> devices = client.ReadDevices(problems);
                    if (devices.Count == 0 && problems.Count == 0)
                        throw new NoLightsException("OpenRGB is running, but it does not list a motherboard, cooler, "
                            + "LED strip or case with lights.");
                    names = devices.ConvertAll<string>(delegate(RgbDevice d) { return d.Name; }).ToArray();
                    work(devices, problems);
                    return;
                }
                catch (DeviceListChangedException)
                {
                    if (attempt == 5) throw;
                    Thread.Sleep(300);
                }
            }
        }

        private static OpenRgbClient Connect()
        {
            try { return new OpenRgbClient(); }
            catch (SocketException)
            {
                throw new NoLightsException("No supported lighting was found: this PC does not have the Gigabyte controller "
                    + "(USB 048D:5711), and OpenRGB's server is not running.\r\n\r\n" + HowTo);
            }
        }
    }
}
