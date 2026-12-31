# Draws every state of the window at several screen scales and fails on any drawing error or cut-off text.
# It runs a separate test copy: off-screen, no tray icon, own settings, and no way to reach the lights.
param([string]$Source = "$PSScriptRoot\..\FanLights.cs")
$ErrorActionPreference = 'Stop'
$id = [guid]::NewGuid().ToString('N')
$dir = Join-Path $env:TEMP "FanLightsTest_$id"
$key = "Software\FanLightsTest_$id"
New-Item $dir -ItemType Directory | Out-Null
$code = [IO.File]::ReadAllText($Source).Replace("`r`n", "`n")

function Set-Text([string]$old, [string]$new) {
    if (-not $script:code.Contains($old)) { throw "The test no longer matches the source: $old" }
    $script:code = $script:code.Replace($old, $new)
}
Set-Text 'Native.HidD_SetFeature(handle, p.Data, p.Data.Length)' 'true'
Set-Text 'Native.HidD_GetFeature(handle, reply, reply.Length)' 'false'
Set-Text 'ProductId = 0x5711' 'ProductId = 0x5FFF'
Set-Text 'pid_5711' 'pid_5fff'
Set-Text 'Software\Microsoft\Windows\CurrentVersion\' "$key\"
Set-Text 'Local\FanLights.' "Local\FanLightsTest_$id."
Set-Text 'Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)' ('@"' + $dir + '"')
Set-Text '{ "SignalRgb", "SignalRgbLauncher" }' "{ `"none_$id`" }"
Set-Text 'tray.Visible = true;' ''
Set-Text 'Text = "Fan Lights";' 'Text = "Fan Lights TEST"; ShowInTaskbar = false;'
Set-Text 'Location = new Point(screen.Left + (screen.Width - Width) / 2' 'Location = new Point(-9000'

$test = @'
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

namespace FanLights
{
    internal static class WindowTest
    {
        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly List<string> errors = new List<string>();
        private static MainForm form;
        private static int failed;

        private static void Set(string field, object value) { typeof(MainForm).GetField(field, Any).SetValue(form, value); }
        private static T Get<T>(string field) { return (T)typeof(MainForm).GetField(field, Any).GetValue(form); }
        private static void Call(string method) { typeof(MainForm).GetMethod(method, Any).Invoke(form, null); }

        private static void Check(string name, string problem)
        {
            Console.WriteLine((problem == null ? "PASS " : "FAIL ") + name + (problem == null ? "" : ": " + problem));
            if (problem != null) failed++;
        }

        private static void Pump(int ms)
        {
            for (DateTime end = DateTime.UtcNow.AddMilliseconds(ms); DateTime.UtcNow < end; Thread.Sleep(10)) Application.DoEvents();
        }

        /// <summary>Drawing errors, from this test's handler or from the log if the app has its own.</summary>
        private static string Errors()
        {
            string log = Path.Combine(Store.Folder, "log.txt");
            if (File.Exists(log))
            {
                foreach (string line in File.ReadAllLines(log)) if (line.Contains("ERROR in the window")) errors.Add(line);
                File.Delete(log);
            }
            string all = errors.Count == 0 ? null : errors.Count + " drawing errors, first: " + errors[0];
            errors.Clear();
            return all;
        }

        private static string CutOff(string field)
        {
            Label l = Get<Label>(field);
            Size need = TextRenderer.MeasureText(l.Text, l.Font, new Size(l.Width, 0), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            return need.Height > l.Height || need.Width > l.Width ? "text cut off: " + l.Text : null;
        }

        private static void State(string expected, string error, bool failedOn, bool? connected, bool waiting, bool userBusy, bool conflict, bool wantsOff, bool confirmed)
        {
            Set("error", error); Set("failedOn", failedOn); Set("connected", connected); Set("waiting", waiting);
            Set("askedUser", waiting); Set("userBusy", userBusy); Set("conflict", conflict); Set("wantsOff", wantsOff); Set("confirmed", confirmed);
            foreach (int dpi in new int[] { 96, 120, 144, 192 })
            {
                Set("dpi", dpi);
                Call("Arrange");
                Call("RefreshView");
                Call("Arrange"); // a second time with the same size: this once left disposed fonts in use
                using (Bitmap b = new Bitmap(form.Width, form.Height)) form.DrawToBitmap(b, new Rectangle(Point.Empty, b.Size));
                Pump(170); // the fade
                string title = Get<Label>("status").Text;
                Check(expected + " at " + dpi * 100 / 96 + "%", Errors() ?? (title == expected ? null : "shows " + title)
                    ?? CutOff("status") ?? CutOff("detail") ?? CutOff("noticeText") ?? CutOff("footerLeft") ?? CutOff("footerRight"));
            }
        }

        [STAThread]
        private static int Main()
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e) { errors.Add(e.Exception.ToString()); };
            Application.EnableVisualStyles();
            form = new MainForm(false, new EventWaitHandle(false, EventResetMode.AutoReset));
            form.Show();
            Pump(700);
            Check("starts", Errors());
            Get<System.Windows.Forms.Timer>("timer").Stop();

            State("Ready", null, false, true, false, false, false, false, false);
            State("Lights did not turn off", "Sending \"x\" to the lighting controller failed", false, true, false, false, false, true, false);
            State("Lights did not turn on", "Unexpected answer from the lighting controller", true, true, false, false, false, false, false);
            State("No supported lights found", null, false, false, false, false, false, false, false);
            State("Waiting for SignalRGB", null, false, true, true, false, false, true, false);
            State("Turning off...", null, false, true, false, true, false, false, false);
            State("SignalRGB is running", null, false, true, false, false, true, true, false);
            Directory.CreateDirectory(Store.Folder);
            Store.Save(false);
            State("Lights are off", null, false, true, false, false, false, true, true);
            State("Lights are set to on", null, false, true, false, false, false, false, false);
            State("Lights are on", null, false, true, false, false, false, false, true);

            // A click while OFF is being repeated in the background must wait its turn, not get lost.
            Set("busy", true);
            typeof(MainForm).GetMethod("Choose", Any).Invoke(form, new object[] { true });
            string during = Get<Label>("status").Text;
            typeof(MainForm).GetMethod("Finished", Any).Invoke(form, new object[] { false, null });
            Pump(1500);
            string after = Get<Label>("status").Text; // the test copy never finds a controller
            Check("a click during a background repeat is kept", during == "Turning on..." && after == "Lights did not turn on" ? null : during + " / " + after);
            Errors();
            form.BeginInvoke((Action)delegate { throw new InvalidOperationException("made by the test"); });
            Pump(300);
            string log = Path.Combine(Store.Folder, "log.txt");
            bool handled = errors.Count == 0 && File.Exists(log) && File.ReadAllText(log).Contains("made by the test");
            Check("an error in the window goes to the log, not to a .NET dialog", handled ? null : "the app did not handle it");
            Console.WriteLine(failed == 0 ? "ALL PASSED" : failed + " FAILED");
            return failed == 0 ? 0 : 1;
        }
    }
}
'@
try {
    [IO.File]::WriteAllText("$dir\app.cs", $code)
    [IO.File]::WriteAllText("$dir\test.cs", $test)
    & "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:exe /platform:x64 /main:FanLights.WindowTest `
        "/win32manifest:$PSScriptRoot\..\app.manifest" "/out:$dir\WindowTest.exe" "$dir\app.cs" "$dir\test.cs"
    if ($LASTEXITCODE) { throw 'The test copy did not build.' }
    & "$dir\WindowTest.exe"
    $result = $LASTEXITCODE
}
finally {
    Remove-Item $dir -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item "HKCU:\$key" -Recurse -Force -ErrorAction SilentlyContinue
}
exit $result
