"""Tests the OpenRGB path against a simulated server. Needs Windows, Python 3 and nothing else.

    python tests/test_openrgb.py

No real lights are touched: each test program is a temporary build that looks for a USB controller
that does not exist, uses another port, and keeps its settings in its own scratch places.
"""
import os
import re
import shutil
import socket
import struct
import subprocess
import sys
import tempfile
import threading
import time
import winreg
from concurrent.futures import ThreadPoolExecutor

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
CSC = os.path.join(os.environ["WINDIR"], r"Microsoft.NET\Framework64\v4.0.30319\csc.exe")
BRIGHT, PER_LED, OWN, AUTOSAVE = 1 << 4, 1 << 5, 1 << 6, 1 << 9
RED, GREEN, WHITE = 0x0000FF, 0x00FF00, 0xFFFFFF


# ---------------------------------------------------------------- simulated server

class Mode:
    def __init__(self, name, flags=0, colors=(), cmin=0, cmax=0, color_mode=0, value=7):
        self.name, self.flags, self.colors = name, flags, list(colors)
        self.cmin, self.cmax, self.color_mode, self.value = cmin, cmax, color_mode, value
        self.smin, self.smax, self.speed, self.direction = 1, 9, 5, 1
        self.bmin, self.bmax, self.brightness = 2, 100, 80

    def pack(self, v):
        raw = self.name.encode() + b"\0"
        out = struct.pack("<H", len(raw)) + raw + struct.pack("<iIII", self.value, self.flags, self.smin, self.smax)
        if v >= 3:
            out += struct.pack("<II", self.bmin, self.bmax)
        out += struct.pack("<III", self.cmin, self.cmax, self.speed)
        if v >= 3:
            out += struct.pack("<I", self.brightness)
        return out + struct.pack("<II", self.direction, self.color_mode) + colors(self.colors)

    def unpack(self, body, v):
        size, = struct.unpack_from("<H", body)
        at = 2 + size
        assert body[2:at] == self.name.encode() + b"\0", "mode name not echoed"
        value, flags = struct.unpack_from("<iI", body, at)
        assert value == self.value, "mode_value not echoed"
        at += 16 + (8 if v >= 3 else 0) + 8
        self.speed, = struct.unpack_from("<I", body, at)
        at += 4
        if v >= 3:
            self.brightness, = struct.unpack_from("<I", body, at)
            at += 4
        self.direction, self.color_mode, n = struct.unpack_from("<IIH", body, at)
        self.colors = list(struct.unpack_from("<%dI" % n, body, at + 10))
        assert len(body) == at + 10 + 4 * n, "mode packet has a wrong length"


class Device:
    def __init__(self, kind, name, modes, leds=(), active=0, location=None):
        self.kind, self.name, self.modes, self.leds, self.active = kind, name, modes, list(leds), active
        self.location = location or "HID: " + name
        self.ignore_writes = False
        self.damage = None

    def pack(self, v):
        out = struct.pack("<i", self.kind) + text(self.name)
        if v >= 1:
            out += text("Vendor")
        out += text("Description") + text("1.0") + text("SERIAL") + text(self.location)
        out += struct.pack("<Hi", len(self.modes), self.active) + b"".join(m.pack(v) for m in self.modes)
        matrix = struct.pack("<II", 1, len(self.leds)) + b"".join(struct.pack("<I", i) for i in range(len(self.leds)))
        out += struct.pack("<H", 1) + text("Zone") + struct.pack("<iIIIH", 1, 0, 300, len(self.leds), len(matrix)) + matrix
        out += struct.pack("<H", len(self.leds)) + b"".join(text("LED %d" % i) + struct.pack("<I", i) for i in range(len(self.leds)))
        out += colors(self.leds)
        out = struct.pack("<I", len(out) + 4) + out
        return self.damage(out) if self.damage else out

    def shown(self):
        m = self.modes[self.active]
        return (m.name, m.speed, m.brightness, m.direction, m.color_mode, tuple(m.colors), tuple(self.leds))


def text(s):
    raw = s.encode() + b"\0"
    return struct.pack("<H", len(raw)) + raw


def colors(values):
    return struct.pack("<H", len(values)) + struct.pack("<%dI" % len(values), *values)


class Server:
    """version None = a server from before versions existed, which never answers packet 40."""

    def __init__(self, port, devices, version=5):
        self.port, self.devices, self.version = port, devices, version
        self.writes, self.errors, self.names, self.requested = [], [], [], set()
        self.on_write = None      # called as on_write(server, connection) after each write
        self.raw_reply = None     # sent instead of any normal answer
        self.silent = False
        self.flood = False
        self.listener = None

    def __enter__(self):
        self.listener = socket.socket()
        self.listener.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
        self.listener.bind(("127.0.0.1", self.port))
        self.listener.listen(8)
        threading.Thread(target=self.accept, daemon=True).start()
        return self

    def __exit__(self, *_):
        self.listener.close()

    def accept(self):
        while True:
            try:
                c, _ = self.listener.accept()
            except OSError:
                return
            threading.Thread(target=self.serve, args=(c,), daemon=True).start()

    @staticmethod
    def packet(device, ident, body=b""):
        return b"ORGB" + struct.pack("<III", device, ident, len(body)) + body

    def serve(self, c):
        v = 0

        def take(n):
            data = b""
            while len(data) < n:
                got = c.recv(n - len(data))
                if not got:
                    raise ConnectionError
                data += got
            return data

        try:
            while True:
                magic, dev, ident, size = struct.unpack("<4sIII", take(16))
                body = take(size)
                assert magic == b"ORGB"
                if self.silent:
                    continue
                if self.flood:
                    while True:
                        c.sendall(self.packet(0, 100) * 50)
                if self.raw_reply:
                    c.sendall(self.raw_reply)
                    continue
                if ident == 40:
                    if self.version is not None:
                        assert body == struct.pack("<I", 3), "client must offer protocol 3"
                        v = min(3, self.version)
                        c.sendall(self.packet(0, 40, struct.pack("<I", self.version)))
                elif ident == 50:
                    self.names.append(body)
                elif ident == 0:
                    c.sendall(self.packet(0, 0, struct.pack("<I", len(self.devices))))
                elif ident == 1:
                    assert body == (b"" if v == 0 else struct.pack("<I", v)), "wrong protocol in device request"
                    self.requested.add(v)
                    c.sendall(self.packet(dev, 1, self.devices[dev].pack(v)))
                else:
                    self.write(dev, ident, body, v)
                    if self.on_write:
                        self.on_write(self, c)
        except (ConnectionError, OSError):
            pass
        except Exception as ex:  # reported by the test, not lost in a thread
            self.errors.append(repr(ex))
        finally:
            c.close()

    def write(self, dev, ident, body, v):
        d = self.devices[dev]
        self.writes.append((d.name, ident, body))
        assert ident in (1050, 1101), "unexpected packet %d" % ident
        assert struct.unpack_from("<I", body)[0] == len(body), "wrong data_size"
        if d.ignore_writes:
            return
        if ident == 1101:
            index, = struct.unpack_from("<i", body, 4)
            d.modes[index].unpack(body[8:], v)
            d.active = index
        else:
            n, = struct.unpack_from("<H", body, 4)
            assert n == len(d.leds) and len(body) == 6 + 4 * n, "wrong LED count"
            d.leds = list(struct.unpack_from("<%dI" % n, body, 6))


def expected_mode(index, mode, v, **changes):
    """The UpdateMode body the documentation asks for, built independently of the app."""
    m = Mode(mode.name)
    m.__dict__.update(mode.__dict__)
    m.__dict__.update(changes)
    body = struct.pack("<i", index) + m.pack(v)
    return struct.pack("<I", len(body) + 4) + body


# ---------------------------------------------------------------- program under test

class App:
    builds = tempfile.mkdtemp(prefix="fanlights_test_")

    def __init__(self, tag, port):
        self.tag = tag
        self.dir = os.path.join(self.builds, tag)
        os.makedirs(self.dir)
        self.state = os.path.join(os.environ["APPDATA"], "FanLightsTest_" + tag)
        self.key = "Software\\FanLightsTest_" + tag
        shutil.rmtree(self.state, ignore_errors=True)
        out = []
        for name in ("FanLights.cs", "OpenRgb.cs"):
            with open(os.path.join(ROOT, name), encoding="utf-8") as f:
                code = f.read()
            for old, new, where in (
                    ("ProductId = 0x5711", "ProductId = 0x5FFF", "FanLights.cs"),
                    ("pid_5711", "pid_5fff", "FanLights.cs"),
                    ("Port = 6742", "Port = %d" % port, "OpenRgb.cs"),
                    ("Local\\FanLights.", "Local\\FanLightsTest_%s." % tag, "FanLights.cs"),
                    ("Software\\Microsoft\\Windows\\CurrentVersion\\", self.key + "\\", "FanLights.cs"),
                    ('ApplicationData), "FanLights")', 'ApplicationData), "FanLightsTest_%s")' % tag, "FanLights.cs"),
                    ('{ "SignalRgb", "SignalRgbLauncher" }', '{ "NoSuchProgram_%s" }' % tag, "FanLights.cs")):
                if name == where:
                    assert old in code, "test build: %r not found" % old
                    code = code.replace(old, new)
            path = os.path.join(self.dir, name)
            with open(path, "w", encoding="utf-8") as f:
                f.write(code)
            out.append(path)
        self.exe = os.path.join(self.dir, "FLTest_%s.exe" % tag)
        subprocess.run([CSC, "/nologo", "/target:winexe", "/platform:x64", "/out:" + self.exe,
                        "/r:System.dll,System.Drawing.dll,System.Windows.Forms.dll"] + out, check=True)

    def run(self, *args):
        began = time.time()
        r = subprocess.run([self.exe] + list(args), stdout=subprocess.PIPE, timeout=60)
        self.seconds = time.time() - began
        return r.returncode, r.stdout.decode("utf-8", "replace")

    def saved_state(self):
        try:
            with open(os.path.join(self.state, "state.txt")) as f:
                return f.read()
        except FileNotFoundError:
            return None

    def forget(self):
        shutil.rmtree(self.state, ignore_errors=True)

    def close(self):
        self.forget()
        for sub in ("\\Run", "\\Explorer\\StartupApproved\\Run", "\\Explorer\\StartupApproved", "\\Explorer", ""):
            try:
                winreg.DeleteKey(winreg.HKEY_CURRENT_USER, self.key + sub)
            except FileNotFoundError:
                pass


results = []


def check(name, ok, detail=""):
    results.append(bool(ok))
    print("%s %s%s" % ("PASS" if ok else "FAIL", name, "" if ok else "   <-- " + str(detail)))


def direct(flags=PER_LED):
    return Mode("Direct", flags, color_mode=1, value=0xFFFF)


def pc():
    """A PC with lights this app should switch, mixed with ones it must leave alone."""
    return [
        Device(5, "Keyboard", [direct(), Mode("Off")], [RED] * 4),
        Device(0, "Board with Off", [direct(), Mode("Off", value=3)], [RED, GREEN, WHITE]),
        Device(1, "RAM", [direct(), Mode("Off")], [RED] * 2),
        Device(3, "Cooler static", [Mode("Rainbow", BRIGHT),
                                    Mode("Static", BRIGHT | OWN, [GREEN, RED], 1, 2, 2, value=-5)], [], active=1),
        Device(2, "GPU", [direct(), Mode("Off")], [RED]),
        Device(4, "Strip direct", [direct(PER_LED | BRIGHT)], [RED, GREEN, RED, GREEN]),
        Device(15, "Case rainbow", [Mode("Static", OWN, [WHITE], 1, 1, 2), Mode("Rainbow Wave", BRIGHT)], [], active=1),
        Device(6, "Mouse", [direct(), Mode("Off")], [RED]),
    ]


IGNORED = {"Keyboard", "RAM", "GPU", "Mouse"}


def dark(d):
    m = d.modes[d.active]
    return m.name == "Off" or not any(d.leds if m.color_mode == 1 else m.colors or [1])


# ---------------------------------------------------------------- tests

def test_versions(app, port):
    for version in (None, 1, 2, 3, 5, 6):
        v = min(3, version or 0)
        t = "protocol %s: " % ("unversioned" if version is None else version)
        devices = pc()
        before = [d.shown() for d in devices]
        board, cooler, strip, case = devices[1], devices[3], devices[5], devices[6]
        want = [
            ("Board with Off", 1101, expected_mode(1, board.modes[1], v)),
            ("Cooler static", 1101, expected_mode(1, cooler.modes[1], v, colors=[0, 0], color_mode=2, brightness=2)),
            ("Strip direct", 1101, expected_mode(0, strip.modes[0], v, brightness=2)),
            ("Strip direct", 1050, struct.pack("<IH4I", 22, 4, 0, 0, 0, 0)),
            ("Case rainbow", 1101, expected_mode(0, case.modes[0], v, colors=[0], color_mode=2)),
        ]
        with Server(port, devices, version) as s:
            code, out = app.run("--off")
            check(t + "OFF succeeds and is saved", code == 0 and app.saved_state() == "off", out)
            check(t + "exact packets, none to ignored devices", s.writes == want, s.writes)
            check(t + "device data asked with the right version", s.requested == {v}, s.requested)
            s.writes.clear()
            code, out = app.run("--on")
            check(t + "ON puts everything back exactly", code == 0 and [d.shown() for d in devices] == before,
                  (out, [d.shown() for d in devices]))
            check(t + "ON leaves ignored devices alone", not IGNORED & {w[0] for w in s.writes}, s.writes)
            check(t + "client name sent, server saw no protocol errors",
                  set(s.names) == {b"Fan Lights\0"} and not s.errors, (s.names, s.errors))
        app.forget()


def test_failures(app, port):
    devices = pc()
    before = [d.shown() for d in devices]
    devices[3].ignore_writes = True
    with Server(port, devices) as s:
        code, out = app.run("--off")
        check("one device fails: reported by name, not a success", code == 1 and "Cooler static" in out
              and "Strip direct" not in out, out)
        check("one device fails: the others are still switched", all(dark(devices[i]) for i in (1, 5, 6)))
        check("one device fails: choice kept so that it is retried", app.saved_state() == "off")
        devices[3].ignore_writes = False
        check("retry succeeds", app.run("--off")[0] == 0 and dark(devices[3]))
        devices[5].ignore_writes = True
        check("ON with one failure is reported", app.run("--on")[0] == 1)
        devices[5].ignore_writes = False
        check("ON retry still ends with the original lighting",
              app.run("--on")[0] == 0 and [d.shown() for d in devices] == before, [d.shown() for d in devices])
    app.forget()

    devices = [Device(0, "Only breathing", [Mode("Breathing", 0)]), Device(3, "Fan", [direct()], [RED])]
    with Server(port, devices) as s:
        code, out = app.run("--off")
        check("device without a dark mode: named, other one switched",
              code == 1 and "Only breathing" in out and dark(devices[1]), out)
    app.forget()

    devices = [Device(0, "Unlit LEDs", [direct(), Mode("Color Cycle", BRIGHT)], [0, 0]),
               Device(3, "No cycle", [Mode("Static", OWN, [0], 1, 1, 2)])]
    with Server(port, devices) as s:
        check("ON with nothing saved: colour cycle, else white", app.run("--on")[0] == 0
              and devices[0].active == 1 and devices[0].modes[1].brightness == 100 and devices[1].modes[0].colors == [WHITE],
              [d.shown() for d in devices])
        app.run("--off")
        for d in devices:
            d.location += " moved"
        check("ON after a device moved: still lights up", app.run("--on")[0] == 0 and not any(map(dark, devices)))
    app.forget()


def test_bad_data(app, port):
    def cut(b): return b[:-7]
    def cut_honest(b): return struct.pack("<I", len(b) - 7) + b[4:-7]
    def longer(b): return struct.pack("<I", len(b) + 3) + b[4:] + b"abc"
    def many_modes(b):
        at = b.index(struct.pack("<Hi", 2, 1))
        return b[:at] + b"\xff\xff" + b[at + 2:]
    for name, damage in (("cut short", cut), ("cut short, size adjusted", cut_honest), ("extra bytes", longer),
                         ("65535 modes", many_modes), ("empty", lambda b: b""), ("4 bytes", lambda b: b[:4])):
        devices = pc()
        devices[3].damage = damage
        with Server(port, devices) as s:
            code, out = app.run("--off")
            check("bad device data (%s): failure shown, no write to it, others switched" % name,
                  code == 1 and "Device 4" in out and "Cooler static" not in {w[0] for w in s.writes}
                  and dark(devices[1]) and dark(devices[5]) and not s.errors, (out, s.errors))
        app.forget()
    devices = pc()
    devices[0].damage = cut
    with Server(port, devices) as s:
        check("bad data for a keyboard does not matter", app.run("--off")[0] == 0 and dark(devices[3]))
    app.forget()


def test_no_changes_without_lights(app, port):
    def refused(name, limit=12):
        code, out = app.run("--off")
        check("%s: error, nothing saved, %d s" % (name, app.seconds),
              code == 1 and app.saved_state() is None and app.seconds < limit, (code, out, app.seconds))
        return out
    out = refused("no server")
    check("no server: says how to get OpenRGB", "openrgb.org" in out and "SDK Server" in out, out)
    with Server(port, [d for d in pc() if d.name in IGNORED]) as s:
        refused("only a keyboard, mouse, RAM and GPU")
        check("... and no writes", not s.writes)
    for name, raw in (("another program on the port", b"HTTP/1.1 400 Bad Request\r\n\r\n"),
                      ("impossible packet size", b"ORGB" + struct.pack("<III", 0, 40, 0xFFFFFFFF)),
                      ("impossible device count", Server.packet(0, 40, struct.pack("<I", 3))
                       + Server.packet(0, 0, struct.pack("<I", 0xFFFFFFFF)))):
        with Server(port, []) as s:
            s.raw_reply = raw
            refused(name)
    with Server(port, pc()) as s:
        s.silent = True
        refused("server that never answers")
    with Server(port, pc()) as s:
        s.flood = True
        refused("server that floods notifications", 40)


def test_connection(app, port):
    devices = pc()
    with Server(port, devices) as s:
        def drop(server, c):
            c.close()
        s.on_write = drop
        code, out = app.run("--off")
        check("connection lost halfway: every device not confirmed is named",
              code == 1 and all(n in out for n in ("Board with Off", "Cooler static", "Strip direct", "Case rainbow")), out)
        s.on_write = None
        check("connection back: retry succeeds", app.run("--off")[0] == 0 and all(dark(devices[i]) for i in (1, 3, 5, 6)))
    app.forget()

    devices = pc()
    before = {d.name: d.shown() for d in devices}
    with Server(port, devices) as s:
        def shuffle(server, c, done=[]):
            if len(done) < 2:
                done.append(1)
                server.devices.insert(0, server.devices.pop())  # every device number changes
                c.sendall(server.packet(0, 100))
        s.on_write = shuffle
        code, out = app.run("--off")
        check("device numbers change twice during OFF: right devices dark", code == 0
              and all(dark(d) for d in s.devices if d.name not in IGNORED) and not s.errors, (out, s.errors))
        check("... and ignored devices never written", not IGNORED & {w[0] for w in s.writes}, s.writes)
        s.on_write = lambda server, c, done=[]: shuffle(server, c, done)
        code, out = app.run("--on")
        check("device numbers change twice during ON: original lighting back",
              code == 0 and {d.name: d.shown() for d in s.devices} == before and not s.errors, (out, s.errors))
    app.forget()


def test_startup(app, port):
    """The real window program: OFF saved, OpenRGB starts later, and is then kept off."""
    os.makedirs(app.state)
    with open(os.path.join(app.state, "state.txt"), "w") as f:
        f.write("off")
    devices = pc() + [Device(3, "Saves itself", [Mode("Static", OWN | AUTOSAVE, [RED], 1, 1, 2)])]
    p = subprocess.Popen([app.exe, "--startup"])
    try:
        time.sleep(7)
        with Server(port, devices) as s:
            wait = time.time() + 20
            while time.time() < wait and not all(dark(d) for d in devices if d.name not in IGNORED):
                time.sleep(0.2)
            check("OpenRGB starts 7 s late: lights go off without a click",
                  all(dark(d) for d in devices if d.name not in IGNORED), [d.shown() for d in devices])
            time.sleep(1)
            s.writes.clear()
            devices[1].active = 0  # something else turns the board back on
            time.sleep(12)
            check("OFF is applied again on schedule", dark(devices[1]), s.writes)
            names = [w[0] for w in s.writes]
            check("a mode that saves itself is not rewritten each time",
                  "Saves itself" not in names and "Strip direct" in names, names)
            check("ignored devices never written", not IGNORED & set(names))
        with open(os.path.join(app.state, "state.txt")) as f:
            check("saved choice unchanged", f.read() == "off")
        try:
            winreg.OpenKey(winreg.HKEY_CURRENT_USER, app.key + "\\Run")
            check("reapplying does not touch startup settings", False)
        except FileNotFoundError:
            check("reapplying does not touch startup settings", True)
    finally:
        p.kill()
        p.wait()


def main():
    tests = [test_versions, test_failures, test_bad_data, test_no_changes_without_lights, test_connection, test_startup]
    apps = []
    try:
        for i, test in enumerate(tests):
            apps.append((test, App(test.__name__[5:], 26742 + i), 26742 + i))
        with ThreadPoolExecutor(len(tests)) as pool:
            for job in [pool.submit(*a) for a in apps]:
                job.result()
    finally:
        for _, app, _ in apps:
            app.close()
        shutil.rmtree(App.builds, ignore_errors=True)
    print("%d of %d checks passed" % (sum(results), len(results)))
    return 0 if all(results) else 1


if __name__ == "__main__":
    sys.exit(main())
