// V3PowerMode - lightweight replacement for Minisforum Space's power mode switcher (Minisforum V3)
//
// EC protocol (reverse-engineered from minisforum.dll):
//   command/status port = 0x6C, data port = 0x68, status bit0 = OBF, bit1 = IBF
//   Set mode : cmd 0xDE, data = 1 (Silent) | 2 (Balanced) | 3 (Performance)
//   Get mode : cmd 0xDE, data 0x04 -> reply 0xB0/0xB1/0xB2 = 1/2/3
//   Fan RPM  : cmd 0xD5, data 0x18 (low byte) / 0x19 (high byte)
//
// Build: see build.cmd (csc from .NET Framework 4.x, ships with Windows)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace V3PowerMode
{
    /// UI strings: French if Windows is in French, English otherwise.
    static class L
    {
        public static readonly bool Fr = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "fr";
        public static string T(string en, string fr) { return Fr ? fr : en; }
    }

    static class Ols
    {
        // Minisforum's build of WinRing0: InitializeOls takes the folder containing WinRing0x64.sys (NULL = exe folder)
        [DllImport("WinRing0x64.dll", CharSet = CharSet.Ansi)] public static extern int InitializeOls(string driverDir);
        [DllImport("WinRing0x64.dll")] public static extern void DeinitializeOls();
        [DllImport("WinRing0x64.dll")] public static extern uint GetDllStatus();
        [DllImport("WinRing0x64.dll")] public static extern byte ReadIoPortByte(ushort port);
        [DllImport("WinRing0x64.dll")] public static extern void WriteIoPortByte(ushort port, byte value);
    }

    class EcException : Exception { public EcException(string m) : base(m) { } }

    static class Ec
    {
        const ushort CMD = 0x6C, DATA = 0x68;
        static readonly object Gate = new object();
        static bool ready;

        public static void Init()
        {
            if (ready) return;
            string dir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            int ok = Ols.InitializeOls(dir);
            uint st = Ols.GetDllStatus();
            if (ok == 0 || st != 0)
                throw new EcException(L.T(
                    "Could not load the WinRing0 driver (status " + st + ").\n" +
                    "Run the app as administrator. If Windows blocks the driver, turn off Memory Integrity and the " +
                    "Microsoft Vulnerable Driver Blocklist (Windows Security > Device security > Core isolation), then reboot.",
                    "Impossible de charger le pilote WinRing0 (statut " + st + ").\n" +
                    "Lancez l'app en administrateur. Si Windows bloque le pilote, désactivez l'Intégrité de la mémoire et la " +
                    "Liste de blocage des pilotes vulnérables (Sécurité Windows > Sécurité de l'appareil > Isolation du noyau), puis redémarrez."));
            ready = true;
        }

        public static void Shutdown() { if (ready) { Ols.DeinitializeOls(); ready = false; } }

        static void WaitIbfClear()
        {
            for (int i = 0; i < 100; i++)
            {
                if ((Ols.ReadIoPortByte(CMD) & 0x02) == 0) return;
                Thread.Sleep(10);
            }
            throw new EcException("EC busy (IBF)");
        }

        static void WaitObfSet()
        {
            for (int i = 0; i < 100; i++)
            {
                if ((Ols.ReadIoPortByte(CMD) & 0x01) != 0) return;
                Thread.Sleep(5);
            }
            throw new EcException("EC not responding (OBF)");
        }

        static void Send(byte cmd, byte data)
        {
            WaitIbfClear(); Ols.WriteIoPortByte(CMD, cmd);
            WaitIbfClear(); Ols.WriteIoPortByte(DATA, data);
        }

        static byte Query(byte cmd, byte index)
        {
            // drain any stale byte left in the output buffer
            if ((Ols.ReadIoPortByte(CMD) & 0x01) != 0) Ols.ReadIoPortByte(DATA);
            Send(cmd, index);
            WaitObfSet();
            return Ols.ReadIoPortByte(DATA);
        }

        /// 1..3, or 0 if unknown
        public static int GetMode()
        {
            lock (Gate)
            {
                byte r = Query(0xDE, 0x04);
                if (r >= 0xB0 && r <= 0xB2) return r - 0xB0 + 1;
                return 0;
            }
        }

        public static void SetMode(int mode)
        {
            if (mode < 1 || mode > 3) throw new ArgumentOutOfRangeException("mode");
            lock (Gate) { Send(0xDE, (byte)mode); }
        }

        public static int GetFanRpm()
        {
            lock (Gate)
            {
                int lo = Query(0xD5, 0x18);
                int hi = Query(0xD5, 0x19);
                return (hi << 8) | lo;
            }
        }

        /// Applies the mode, then reads it back to verify (up to 3 attempts).
        public static bool ApplyVerified(int mode)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    SetMode(mode);
                    Thread.Sleep(300);
                    if (GetMode() == mode) return true;
                }
                catch (EcException) { }
                Thread.Sleep(300);
            }
            return false;
        }
    }

    class Settings
    {
        public int Mode = 2, AcMode = 3, DcMode = 2;
        public bool Auto = false;

        static string Dir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "V3PowerMode"); } }
        static string FilePath { get { return Path.Combine(Dir, "settings.ini"); } }

        public static Settings Load()
        {
            var s = new Settings();
            try
            {
                if (!File.Exists(FilePath)) return s;
                foreach (var line in File.ReadAllLines(FilePath))
                {
                    var kv = line.Split(new[] { '=' }, 2);
                    if (kv.Length != 2) continue;
                    string k = kv[0].Trim(), v = kv[1].Trim();
                    int n; int.TryParse(v, out n);
                    if (k == "Mode" && n >= 1 && n <= 3) s.Mode = n;
                    else if (k == "AcMode" && n >= 1 && n <= 3) s.AcMode = n;
                    else if (k == "DcMode" && n >= 1 && n <= 3) s.DcMode = n;
                    else if (k == "Auto") s.Auto = v == "1";
                }
            }
            catch { }
            return s;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                File.WriteAllLines(FilePath, new[] {
                    "Mode=" + Mode, "AcMode=" + AcMode, "DcMode=" + DcMode, "Auto=" + (Auto ? "1" : "0") });
            }
            catch { }
        }
    }

    static class Startup
    {
        const string TaskName = "V3PowerMode";

        static int Run(string args, out string output)
        {
            var psi = new ProcessStartInfo("schtasks.exe", args)
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using (var p = Process.Start(psi))
            {
                output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                p.WaitForExit();
                return p.ExitCode;
            }
        }

        public static bool IsEnabled()
        {
            string o; return Run("/query /tn \"" + TaskName + "\"", out o) == 0;
        }

        /// Logon task with highest privileges: starts elevated without a UAC prompt, also on battery.
        public static void Enable()
        {
            string exe = Application.ExecutablePath;
            string user = Environment.UserDomainName + "\\" + Environment.UserName;
            string xml =
"<?xml version=\"1.0\" encoding=\"UTF-16\"?>\n" +
"<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\n" +
"  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + Esc(user) + "</UserId><Delay>PT5S</Delay></LogonTrigger></Triggers>\n" +
"  <Principals><Principal id=\"Author\"><UserId>" + Esc(user) + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>\n" +
"  <Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>" +
"<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>" +
"<ExecutionTimeLimit>PT0S</ExecutionTimeLimit><Priority>5</Priority></Settings>\n" +
"  <Actions Context=\"Author\"><Exec><Command>" + Esc(exe) + "</Command></Exec></Actions>\n" +
"</Task>";
            string tmp = Path.Combine(Path.GetTempPath(), "V3PowerMode_task.xml");
            File.WriteAllText(tmp, xml, System.Text.Encoding.Unicode);
            string o;
            int rc = Run("/create /tn \"" + TaskName + "\" /xml \"" + tmp + "\" /f", out o);
            try { File.Delete(tmp); } catch { }
            if (rc != 0) throw new Exception(o.Trim());
        }

        public static void Disable()
        {
            string o; Run("/delete /tn \"" + TaskName + "\" /f", out o);
        }

        static string Esc(string s) { return System.Security.SecurityElement.Escape(s); }
    }

    class TrayApp : ApplicationContext
    {
        static readonly string[] Names = {
            "?",
            L.T("Silent", "Silencieux"),
            L.T("Balanced", "Équilibré"),
            "Performance" };
        static readonly Color[] Colors = { Color.Gray, Color.FromArgb(52, 120, 246), Color.FromArgb(46, 160, 67), Color.FromArgb(230, 70, 50) };
        static readonly string[] Letters = { "?", "S", L.T("B", "É"), "P" };

        readonly NotifyIcon tray = new NotifyIcon();
        readonly Icon[] icons = new Icon[4];
        readonly Settings settings = Settings.Load();
        readonly SynchronizationContext ui;
        readonly System.Windows.Forms.Timer poll = new System.Windows.Forms.Timer();
        readonly Control invoker = new Control();

        ToolStripMenuItem[] modeItems = new ToolStripMenuItem[4];
        ToolStripMenuItem fanItem, statusItem, autoItem, startupItem;
        ToolStripMenuItem[] acItems = new ToolStripMenuItem[4], dcItems = new ToolStripMenuItem[4];
        Font regularFont, boldFont;
        int currentMode = 0, fanRpm = -1;
        bool busy;

        public TrayApp()
        {
            invoker.CreateControl();
            ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            for (int i = 0; i < 4; i++) icons[i] = MakeIcon(Letters[i], Colors[i]);

            BuildMenu();
            tray.Icon = icons[0];
            tray.Text = "V3 Power Mode";
            tray.Visible = true;
            tray.MouseUp += (s, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    // left click opens the menu too (handy with a finger in tablet mode)
                    var mi = typeof(NotifyIcon).GetMethod("ShowContextMenu",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    if (mi != null) mi.Invoke(tray, null);
                }
            };

            SystemEvents.PowerModeChanged += OnPowerModeChanged;

            poll.Interval = 5000;
            poll.Tick += (s, e) => Refresh();
            poll.Start();

            // on launch, re-apply the wanted mode (the firmware does not always keep it)
            ApplyDesired();
        }

        int Desired()
        {
            if (!settings.Auto) return settings.Mode;
            return SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline ? settings.DcMode : settings.AcMode;
        }

        void BuildMenu()
        {
            var m = new ContextMenuStrip();
            m.Font = new Font("Segoe UI", 11f);   // large, touch friendly
            regularFont = new Font(m.Font, FontStyle.Regular);
            boldFont = new Font(m.Font, FontStyle.Bold);
            statusItem = new ToolStripMenuItem("Mode: ?") { Enabled = false };
            fanItem = new ToolStripMenuItem(L.T("Fan: ?", "Ventilateur : ?")) { Enabled = false };
            m.Items.Add(statusItem);
            m.Items.Add(fanItem);
            m.Items.Add(new ToolStripSeparator());
            for (int i = 1; i <= 3; i++)
            {
                int mode = i;
                modeItems[i] = new ToolStripMenuItem(Names[i], BulletImage(Colors[i]), (s, e) => UserPick(mode));
                m.Items.Add(modeItems[i]);
            }
            m.Items.Add(new ToolStripSeparator());

            autoItem = new ToolStripMenuItem(L.T("Auto AC / battery", "Auto secteur / batterie"), null, (s, e) =>
            {
                settings.Auto = !settings.Auto; settings.Save(); UpdateMenu(); ApplyDesired();
            });
            m.Items.Add(autoItem);
            var ac = new ToolStripMenuItem(L.T("On AC power", "Sur secteur"));
            var dc = new ToolStripMenuItem(L.T("On battery", "Sur batterie"));
            for (int i = 1; i <= 3; i++)
            {
                int mode = i;
                acItems[i] = new ToolStripMenuItem(Names[i], null, (s, e) => { settings.AcMode = mode; settings.Save(); UpdateMenu(); if (settings.Auto) ApplyDesired(); });
                dcItems[i] = new ToolStripMenuItem(Names[i], null, (s, e) => { settings.DcMode = mode; settings.Save(); UpdateMenu(); if (settings.Auto) ApplyDesired(); });
                ac.DropDownItems.Add(acItems[i]);
                dc.DropDownItems.Add(dcItems[i]);
            }
            m.Items.Add(ac);
            m.Items.Add(dc);
            m.Items.Add(new ToolStripSeparator());

            startupItem = new ToolStripMenuItem(L.T("Start with Windows", "Démarrer avec Windows"), null, (s, e) =>
            {
                try { if (Startup.IsEnabled()) Startup.Disable(); else Startup.Enable(); }
                catch (Exception ex) { Balloon(L.T("Error", "Erreur"), ex.Message, ToolTipIcon.Error); }
                UpdateMenu();
            });
            m.Items.Add(startupItem);
            m.Items.Add(new ToolStripMenuItem(L.T("Exit", "Quitter"), null, (s, e) => ExitThread()));
            m.Opening += (s, e) => UpdateMenu();
            tray.ContextMenuStrip = m;
        }

        void UpdateMenu()
        {
            for (int i = 1; i <= 3; i++)
            {
                modeItems[i].Checked = currentMode == i;
                modeItems[i].Font = currentMode == i ? boldFont : regularFont;
                acItems[i].Checked = settings.AcMode == i;
                dcItems[i].Checked = settings.DcMode == i;
            }
            autoItem.Checked = settings.Auto;
            statusItem.Text = L.T("Mode: ", "Mode : ") + Names[currentMode] + (busy ? L.T(" (switching…)", " (changement…)") : "");
            fanItem.Text = L.T("Fan: ", "Ventilateur : ") +
                (fanRpm < 0 ? "?" : fanRpm == 0 ? L.T("stopped", "arrêté") : fanRpm + L.T(" RPM", " tr/min"));
            try { startupItem.Checked = Startup.IsEnabled(); } catch { }
        }

        void UserPick(int mode)
        {
            if (settings.Auto)
            {
                if (SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline) settings.DcMode = mode;
                else settings.AcMode = mode;
            }
            settings.Mode = mode;
            settings.Save();
            Apply(mode);
        }

        void ApplyDesired() { Apply(Desired()); }

        void Apply(int mode)
        {
            busy = true; SetUi();
            Task.Run(() =>
            {
                bool ok = false; string err = null;
                try { ok = Ec.ApplyVerified(mode); } catch (Exception ex) { err = ex.Message; }
                ui.Post(_ =>
                {
                    busy = false;
                    if (!ok) Balloon("V3 Power Mode", err ?? L.T(
                        "Could not apply the " + Names[mode] + " mode.",
                        "Le mode " + Names[mode] + " n'a pas pu être appliqué."), ToolTipIcon.Warning);
                    Refresh();
                }, null);
            });
        }

        void Refresh()
        {
            if (busy) return;
            Task.Run(() =>
            {
                int m = 0, f = -1;
                try { m = Ec.GetMode(); } catch { }
                try { f = Ec.GetFanRpm(); } catch { }
                ui.Post(_ => { currentMode = m; fanRpm = f; SetUi(); }, null);
            });
        }

        void SetUi()
        {
            tray.Icon = icons[currentMode];
            string t = "V3 Power Mode — " + Names[currentMode];
            if (fanRpm > 0) t += "\n" + L.T("Fan: ", "Ventilateur : ") + fanRpm + L.T(" RPM", " tr/min");
            if (settings.Auto) t += "\n" + L.T("(auto AC/battery)", "(auto secteur/batterie)");
            tray.Text = t.Length > 63 ? t.Substring(0, 63) : t;
        }

        void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume)
            {
                // give the EC time to wake up, then re-apply
                ui.Post(_ =>
                {
                    var t = new System.Windows.Forms.Timer { Interval = 3000 };
                    t.Tick += (s, a) => { t.Stop(); t.Dispose(); ApplyDesired(); };
                    t.Start();
                }, null);
            }
            else if (e.Mode == PowerModes.StatusChange && settings.Auto)
            {
                ui.Post(_ => { if (Desired() != currentMode) ApplyDesired(); }, null);
            }
        }

        void Balloon(string title, string text, ToolTipIcon icon)
        {
            tray.BalloonTipTitle = title; tray.BalloonTipText = text; tray.BalloonTipIcon = icon;
            tray.ShowBalloonTip(5000);
        }

        protected override void ExitThreadCore()
        {
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            poll.Stop();
            tray.Visible = false;
            tray.Dispose();
            Ec.Shutdown();
            base.ExitThreadCore();
        }

        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

        static Icon MakeIcon(string letter, Color c)
        {
            int sz = SystemInformation.SmallIconSize.Width * 2; // crisp on HiDPI screens
            if (sz < 32) sz = 32;
            using (var bmp = new Bitmap(sz, sz))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                using (var b = new SolidBrush(c)) g.FillEllipse(b, 1, 1, sz - 2, sz - 2);
                using (var f = new Font("Segoe UI", sz * 0.48f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString(letter, f, Brushes.White, new RectangleF(0, sz * 0.03f, sz, sz), sf);
                IntPtr h = bmp.GetHicon();
                var ic = (Icon)Icon.FromHandle(h).Clone();
                DestroyIcon(h);
                return ic;
            }
        }

        static Image BulletImage(Color c)
        {
            var bmp = new Bitmap(16, 16);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var b = new SolidBrush(c)) g.FillEllipse(b, 2, 2, 12, 12);
            }
            return bmp;
        }
    }

    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            // Command line: V3PowerMode.exe silent|balanced|performance|status
            if (args.Length > 0)
            {
                AttachConsole(-1);
                string a = args[0].ToLowerInvariant().TrimStart('-', '/');
                var map = new Dictionary<string, int> {
                    {"silent",1},{"quiet",1},{"silencieux",1},{"1",1},
                    {"balanced",2},{"balance",2},{"equilibre",2},{"2",2},
                    {"performance",3},{"perf",3},{"3",3} };
                try
                {
                    Ec.Init();
                    if (a == "status")
                    {
                        Console.WriteLine("mode=" + Ec.GetMode() + " fan=" + Ec.GetFanRpm());
                        return 0;
                    }
                    int mode;
                    if (!map.TryGetValue(a, out mode))
                    {
                        Console.WriteLine("Usage: V3PowerMode.exe [silent|balanced|performance|status]");
                        return 2;
                    }
                    bool ok = Ec.ApplyVerified(mode);
                    Console.WriteLine(ok ? "OK mode=" + mode : "FAILED");
                    return ok ? 0 : 1;
                }
                catch (Exception ex) { Console.WriteLine("Error: " + ex.Message); return 1; }
                finally { Ec.Shutdown(); }
            }

            bool created;
            using (var mtx = new Mutex(true, "Global\\V3PowerMode_SingleInstance", out created))
            {
                if (!created) return 0;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                try { Ec.Init(); }
                catch (Exception ex)
                {
                    MessageBox.Show(ex.Message, "V3 Power Mode", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 1;
                }
                Application.Run(new TrayApp());
            }
            return 0;
        }

        [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);
    }
}
