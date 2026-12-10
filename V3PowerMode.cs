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
using System.ComponentModel;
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

    /// Fan speeds (RPM) and temperatures (°C) reported by the EC; -1 = unknown / not available.
    struct Sensors
    {
        public int CpuFan, SysFan, CpuTemp, SysTemp;
        public static readonly Sensors Unknown = new Sensors { CpuFan = -1, SysFan = -1, CpuTemp = -1, SysTemp = -1 };

        public static int Rpm(long v) { return v < 0 || v >= 0xFFFF ? -1 : (int)v; }          // BIOS shows 0xFFFF as N/A
        public static int Temp(long v) { return v <= 0 || v > 125 ? -1 : (int)v; }
    }

    interface IEcBackend
    {
        string Name { get; }
        int GetMode();          // 1..3, or 0 if unknown
        void SetMode(int mode);
        Sensors ReadSensors();
        void Shutdown();
    }

    /// Picks the backend: PawnIO (works with Memory integrity / driver blocklist on) if installed with the
    /// MinisforumV3EC module, otherwise Minisforum's WinRing0.
    static class Ec
    {
        static IEcBackend backend;
        static readonly object Gate = new object();

        public static string BackendName { get { return backend == null ? "none" : backend.Name; } }

        public static void Init()
        {
            if (backend != null) return;
            string pawnErr = null;
            try { backend = PawnIoEc.TryCreate(); }
            catch (Exception ex) { pawnErr = ex.Message; }
            if (backend != null) return;
            try { WinRing0Ec.Init(); backend = new WinRing0Ec(); }
            catch (EcException ex)
            {
                if (pawnErr != null) throw new EcException("PawnIO: " + pawnErr + "\n\n" + ex.Message);
                throw;
            }
        }

        public static void Shutdown() { if (backend != null) { backend.Shutdown(); backend = null; } }
        public static int GetMode() { lock (Gate) return backend.GetMode(); }
        public static void SetMode(int mode)
        {
            if (mode < 1 || mode > 3) throw new ArgumentOutOfRangeException("mode");
            lock (Gate) backend.SetMode(mode);
        }
        public static Sensors ReadSensors() { lock (Gate) return backend.ReadSensors(); }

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

    /// PawnIO backend: runs the MinisforumV3EC module (ships next to the exe as MinisforumV3EC.bin, signed,
    /// or MinisforumV3EC.amx, unsigned, which only loads with PawnIO's unrestricted edition).
    class PawnIoEc : IEcBackend
    {
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int OpenFn(out IntPtr handle);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int LoadFn(IntPtr handle, byte[] blob, UIntPtr size);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CloseFn(IntPtr handle);
        [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        delegate int ExecuteFn(IntPtr handle, string name, ulong[] input, UIntPtr inSize, ulong[] output, UIntPtr outSize, out UIntPtr returned);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryW(string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] static extern IntPtr GetProcAddress(IntPtr module, string name);

        readonly IntPtr handle;
        readonly ExecuteFn execute;
        readonly CloseFn close;
        readonly Mutex ecMutex;

        public string Name { get; private set; }

        PawnIoEc(IntPtr handle, ExecuteFn execute, CloseFn close, string name)
        {
            this.handle = handle; this.execute = execute; this.close = close; Name = name;
            // Convention shared by PawnIO users (LibreHardwareMonitor, FanControl...) to serialise EC access
            ecMutex = new Mutex(false, "Global\\Access_EC");
        }

        static string FindModule(out bool signed)
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            string bin = Path.Combine(dir, "MinisforumV3EC.bin");
            string amx = Path.Combine(dir, "MinisforumV3EC.amx");
            signed = File.Exists(bin);
            return signed ? bin : File.Exists(amx) ? amx : null;
        }

        static string FindLib()
        {
            string loc = null;
            using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO"))
                if (k != null) loc = k.GetValue("InstallLocation") as string;
            if (string.IsNullOrEmpty(loc))
                loc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO");
            string lib = Path.Combine(loc, "PawnIOLib.dll");
            return File.Exists(lib) ? lib : null;
        }

        static T Fn<T>(IntPtr lib, string name) where T : class
        {
            IntPtr p = GetProcAddress(lib, name);
            if (p == IntPtr.Zero) throw new EcException("PawnIOLib: missing " + name);
            return Marshal.GetDelegateForFunctionPointer(p, typeof(T)) as T;
        }

        /// Returns null when PawnIO or the module is not installed; throws if they are but loading fails.
        public static PawnIoEc TryCreate()
        {
            bool signed;
            string module = FindModule(out signed);
            string libPath = FindLib();
            if (module == null || libPath == null) return null;

            IntPtr lib = LoadLibraryW(libPath);
            if (lib == IntPtr.Zero) throw new EcException("cannot load " + libPath);
            var open = Fn<OpenFn>(lib, "pawnio_open");
            var load = Fn<LoadFn>(lib, "pawnio_load");
            var exec = Fn<ExecuteFn>(lib, "pawnio_execute");
            var close = Fn<CloseFn>(lib, "pawnio_close");

            byte[] blob = File.ReadAllBytes(module);
            // A raw .amx starts with its size then the 0xF1E1 magic: prepend an empty signature header
            if (blob.Length > 6 && blob[4] == 0xE1 && blob[5] == 0xF1)
            {
                var b = new byte[blob.Length + 4];
                Buffer.BlockCopy(blob, 0, b, 4, blob.Length);
                blob = b;
            }

            IntPtr h;
            int hr = open(out h);
            if (hr < 0) throw new EcException(string.Format("pawnio_open failed (0x{0:X8})", hr));
            hr = load(h, blob, (UIntPtr)blob.Length);
            if (hr < 0)
            {
                close(h);
                throw new EcException(string.Format("loading {0} failed (0x{1:X8}){2}", Path.GetFileName(module), hr,
                    signed ? "" : " - unsigned modules need PawnIO's unrestricted edition"));
            }
            return new PawnIoEc(h, exec, close, "PawnIO" + (signed ? "" : " (unsigned module)"));
        }

        ulong[] Call(string fn, ulong[] input, int outCells)
        {
            var output = new ulong[Math.Max(outCells, 1)];
            UIntPtr ret;
            bool owned = false;
            try
            {
                try { owned = ecMutex.WaitOne(1000); } catch (AbandonedMutexException) { owned = true; }
                int hr = execute(handle, fn, input ?? new ulong[1], (UIntPtr)(input == null ? 0 : input.Length),
                    output, (UIntPtr)outCells, out ret);
                if (hr < 0) throw new EcException(string.Format("{0} failed (0x{1:X8})", fn, hr));
            }
            finally { if (owned) ecMutex.ReleaseMutex(); }
            return output;
        }

        public int GetMode() { return (int)Call("ioctl_get_thermal_mode", null, 1)[0]; }
        public void SetMode(int mode) { Call("ioctl_set_thermal_mode", new[] { (ulong)mode }, 0); }
        public Sensors ReadSensors()
        {
            var s = Sensors.Unknown;
            try { var f = Call("ioctl_read_fans", null, 2); s.CpuFan = Sensors.Rpm((long)f[0]); s.SysFan = Sensors.Rpm((long)f[1]); } catch (EcException) { }
            try { var t = Call("ioctl_read_temps", null, 2); s.CpuTemp = Sensors.Temp((long)t[0]); s.SysTemp = Sensors.Temp((long)t[1]); } catch (EcException) { }
            return s;
        }
        public void Shutdown() { try { close(handle); } catch { } ecMutex.Dispose(); }
    }

    /// WinRing0 backend (Minisforum's build of the driver). Needs Memory integrity and the
    /// Microsoft Vulnerable Driver Blocklist turned off.
    class WinRing0Ec : IEcBackend
    {
        const ushort CMD = 0x6C, DATA = 0x68;
        static bool ready;

        public string Name { get { return "WinRing0"; } }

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

        public void Shutdown() { if (ready) { Ols.DeinitializeOls(); ready = false; } }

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
        public int GetMode()
        {
            byte r = Query(0xDE, 0x04);
            if (r >= 0xB0 && r <= 0xB2) return r - 0xB0 + 1;
            return 0;
        }

        public void SetMode(int mode) { Send(0xDE, (byte)mode); }

        /// 16-bit fan value: high, low, then high again (retry if the high byte changed in between)
        static int ReadFan(byte loIdx, byte hiIdx)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                int hi1 = Query(0xD5, hiIdx), lo = Query(0xD5, loIdx), hi2 = Query(0xD5, hiIdx);
                if (hi1 == hi2) return Sensors.Rpm((hi1 << 8) | lo);
            }
            return -1;
        }

        public Sensors ReadSensors()
        {
            var s = Sensors.Unknown;
            try { s.CpuFan = ReadFan(0x18, 0x19); s.SysFan = ReadFan(0x16, 0x17); } catch (EcException) { }
            try { s.CpuTemp = Sensors.Temp(Query(0xDD, 0x20)); s.SysTemp = Sensors.Temp(Query(0xDD, 0x21)); } catch (EcException) { }
            return s;
        }
    }

    /// Refresh rate of the built-in panel (2560x1600: 60 or 165 Hz), via the documented display-settings API.
    static class Display
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
            public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
            public int dmFields, dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
            public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
            public short dmLogPixels;
            public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency, dmICMMethod, dmICMIntent,
                dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
        }
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettingsW(string dev, int mode, ref DEVMODE dm);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int ChangeDisplaySettingsExW(string dev, ref DEVMODE dm, IntPtr hwnd, int flags, IntPtr param);
        const int ENUM_CURRENT_SETTINGS = -1, DM_DISPLAYFREQUENCY = 0x400000, CDS_UPDATEREGISTRY = 1, DISP_CHANGE_SUCCESSFUL = 0;

        static DEVMODE Cur()
        {
            var dm = new DEVMODE { dmSize = (short)Marshal.SizeOf(typeof(DEVMODE)) };
            EnumDisplaySettingsW(null, ENUM_CURRENT_SETTINGS, ref dm);
            return dm;
        }

        public static int Current() { return Cur().dmDisplayFrequency; }

        /// Refresh rates offered at the current resolution and colour depth, ascending.
        public static List<int> Frequencies()
        {
            var cur = Cur();
            var set = new SortedSet<int>();
            var dm = new DEVMODE { dmSize = cur.dmSize };
            for (int i = 0; EnumDisplaySettingsW(null, i, ref dm); i++)
                if (dm.dmPelsWidth == cur.dmPelsWidth && dm.dmPelsHeight == cur.dmPelsHeight &&
                    dm.dmBitsPerPel == cur.dmBitsPerPel && dm.dmDisplayFrequency > 1)
                    set.Add(dm.dmDisplayFrequency);
            return new List<int>(set);
        }

        /// Lowest rate on battery, highest on AC. Returns the rate set, or 0 if nothing changed.
        public static int ApplyForPower(bool onBattery)
        {
            var f = Frequencies();
            if (f.Count < 2) return 0;
            int want = onBattery ? f[0] : f[f.Count - 1];
            var dm = Cur();
            if (dm.dmDisplayFrequency == want) return 0;
            dm.dmDisplayFrequency = want;
            dm.dmFields = DM_DISPLAYFREQUENCY;
            return ChangeDisplaySettingsExW(null, ref dm, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero) == DISP_CHANGE_SUCCESSFUL ? want : 0;
        }
    }

    /// Reports screen on / off / dimmed through GUID_CONSOLE_DISPLAY_STATE power notifications.
    /// Modern standby turns the screen off without a classic suspend, so this is the reliable signal.
    sealed class DisplayStateWatcher : NativeWindow, IDisposable
    {
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        struct POWERBROADCAST_SETTING { public Guid PowerSetting; public uint DataLength; public byte Data; }
        [DllImport("user32.dll", SetLastError = true)] static extern IntPtr RegisterPowerSettingNotification(IntPtr h, ref Guid g, int flags);
        [DllImport("user32.dll")] static extern bool UnregisterPowerSettingNotification(IntPtr h);
        static Guid GUID_CONSOLE_DISPLAY_STATE = new Guid("6FE69556-704A-47A0-8F24-C28D936FDA47");
        const int WM_POWERBROADCAST = 0x0218, PBT_POWERSETTINGCHANGE = 0x8013;

        readonly Action<int> onChange;
        IntPtr reg;
        public bool IsOn { get; private set; }

        public DisplayStateWatcher(Action<int> onChange)
        {
            this.onChange = onChange;
            IsOn = true;
            CreateHandle(new CreateParams());
            reg = RegisterPowerSettingNotification(Handle, ref GUID_CONSOLE_DISPLAY_STATE, 0);
            if (reg == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_POWERBROADCAST && (int)m.WParam == PBT_POWERSETTINGCHANGE && m.LParam != IntPtr.Zero)
            {
                var s = (POWERBROADCAST_SETTING)Marshal.PtrToStructure(m.LParam, typeof(POWERBROADCAST_SETTING));
                if (s.PowerSetting == GUID_CONSOLE_DISPLAY_STATE)
                {
                    IsOn = s.Data != 0;   // 0 = off, 1 = on, 2 = dimmed (still visible)
                    onChange(s.Data);
                }
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (reg != IntPtr.Zero) { UnregisterPowerSettingNotification(reg); reg = IntPtr.Zero; }
            DestroyHandle();
        }
    }

    class Settings
    {
        public int Mode = 2, AcMode = 3, DcMode = 2;
        public bool Auto = false, AutoHz = false;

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
                    else if (k == "AutoHz") s.AutoHz = v == "1";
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
                    "Mode=" + Mode, "AcMode=" + AcMode, "DcMode=" + DcMode, "Auto=" + (Auto ? "1" : "0"), "AutoHz=" + (AutoHz ? "1" : "0") });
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
        // unknown (grey), silent (dim slate), balanced (green), performance (red-orange)
        static readonly Color[] Colors = { Color.FromArgb(139, 143, 150), Color.FromArgb(82, 90, 102), Color.FromArgb(46, 158, 74), Color.FromArgb(229, 67, 46) };

        readonly NotifyIcon tray = new NotifyIcon();
        readonly Icon[] icons = new Icon[4];
        readonly Settings settings = Settings.Load();
        readonly SynchronizationContext ui;
        readonly System.Windows.Forms.Timer poll = new System.Windows.Forms.Timer();
        readonly Control invoker = new Control();
        public const string ExitEventName = "Global\\V3PowerMode_Exit";
        EventWaitHandle exitEvent;
        RegisteredWaitHandle exitWait;
        DisplayStateWatcher displayWatch;
        bool displayPending;

        ToolStripMenuItem[] modeItems = new ToolStripMenuItem[4];
        ToolStripMenuItem cpuItem, sysItem, statusItem, autoItem, autoHzItem, startupItem;
        ToolStripMenuItem[] acItems = new ToolStripMenuItem[4], dcItems = new ToolStripMenuItem[4];
        Font regularFont, boldFont;
        int currentMode = 0;
        Sensors sensors = Sensors.Unknown;
        bool busy;

        public TrayApp()
        {
            invoker.CreateControl();
            ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            for (int i = 0; i < 4; i++) icons[i] = MakeIcon(i);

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
            try { displayWatch = new DisplayStateWatcher(OnDisplayState); }
            catch (Exception ex) { Program.Log("display watcher unavailable: " + ex.Message); }
            Program.Log("started (backend " + Ec.BackendName + ", screen " + Display.Current() + " Hz, " +
                (SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline ? "battery" : "AC") + ")");

            // The installer / uninstaller signal this event to close the app cleanly. Killing it while the
            // WinRing0 driver is open leaves the driver unusable for a minute or more.
            exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ExitEventName);
            exitWait = ThreadPool.RegisterWaitForSingleObject(exitEvent,
                (st, timedOut) => ui.Post(_ => ExitThread(), null), null, Timeout.Infinite, true);

            poll.Interval = 5000;
            poll.Tick += (s, e) => Refresh();
            poll.Start();

            // on launch, re-apply the wanted mode (the firmware does not always keep it)
            ApplyDesired();
            ApplyDisplay("startup");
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
            cpuItem = new ToolStripMenuItem("CPU") { Enabled = false };
            sysItem = new ToolStripMenuItem(L.T("System", "Système")) { Enabled = false };
            m.Items.Add(statusItem);
            m.Items.Add(cpuItem);
            m.Items.Add(sysItem);
            m.Items.Add(new ToolStripSeparator());
            for (int i = 1; i <= 3; i++)
            {
                int mode = i;
                modeItems[i] = new ToolStripMenuItem(Names[i], BulletImage(i), (s, e) => UserPick(mode));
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
            autoHzItem = new ToolStripMenuItem(L.T("Screen: low Hz on battery", "Écran : Hz réduits sur batterie"), null, (s, e) =>
            {
                settings.AutoHz = !settings.AutoHz; settings.Save(); UpdateMenu();
                if (settings.AutoHz) ApplyDisplay("option turned on");
            });
            m.Items.Add(autoHzItem);
            m.Items.Add(new ToolStripSeparator());

            startupItem = new ToolStripMenuItem(L.T("Start with Windows", "Démarrer avec Windows"), null, (s, e) =>
            {
                try { if (Startup.IsEnabled()) Startup.Disable(); else Startup.Enable(); }
                catch (Exception ex) { Balloon(L.T("Error", "Erreur"), ex.Message, ToolTipIcon.Error); }
                UpdateMenu();
            });
            m.Items.Add(startupItem);
            m.Items.Add(new ToolStripMenuItem(L.T("Restart into BIOS…", "Redémarrer dans le BIOS…"), null, (s, e) => RestartToFirmware()));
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
            autoHzItem.Checked = settings.AutoHz;
            cpuItem.Text = "CPU : " + SensorText(sensors.CpuTemp, sensors.CpuFan);
            sysItem.Text = L.T("System: ", "Système : ") + SensorText(sensors.SysTemp, sensors.SysFan);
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
                int m = 0; var sn = Sensors.Unknown;
                try { m = Ec.GetMode(); } catch { }
                try { sn = Ec.ReadSensors(); } catch { }
                ui.Post(_ => { currentMode = m; sensors = sn; SetUi(); }, null);
            });
        }

        void SetUi()
        {
            tray.Icon = icons[currentMode];
            string t = "V3 Power Mode — " + Names[currentMode] + (settings.Auto ? " (auto)" : "");
            if (sensors.CpuTemp > 0) t += "\nCPU " + sensors.CpuTemp + " °C";
            if (sensors.CpuFan > 0) t += (sensors.CpuTemp > 0 ? " · " : "\n") + sensors.CpuFan + L.T(" RPM", " tr/min");
            int hz = 0;
            try { hz = Display.Current(); } catch { }
            if (hz > 1) t += "\n" + L.T("Screen ", "Écran ") + hz + " Hz";
            SetTrayText(t);
        }

        /// NotifyIcon.Text refuses more than 63 chars, while Windows accepts 127: set the private field
        /// directly (stable in .NET Framework 4.x); fall back to a truncated text if that fails.
        void SetTrayText(string t)
        {
            if (t.Length > 127) t = t.Substring(0, 127);
            if (t.Length > 63)
            {
                try
                {
                    var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                    var field = typeof(NotifyIcon).GetField("text", flags);
                    var update = typeof(NotifyIcon).GetMethod("UpdateIcon", flags);
                    if (field != null && update != null)
                    {
                        field.SetValue(tray, t);
                        if (tray.Visible) update.Invoke(tray, new object[] { true });
                        return;
                    }
                }
                catch { }
                t = t.Substring(0, 63);
            }
            tray.Text = t;
        }

        void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Suspend) Program.Log("suspend");
            else if (e.Mode == PowerModes.Resume) Program.Log("resume");
            else if (e.Mode == PowerModes.StatusChange)
                Program.Log("power status: " + SystemInformation.PowerStatus.PowerLineStatus + ", battery " +
                    (int)(SystemInformation.PowerStatus.BatteryLifePercent * 100) + " %");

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
            else if (e.Mode == PowerModes.StatusChange)
            {
                ui.Post(_ =>
                {
                    if (settings.Auto && Desired() != currentMode) ApplyDesired();
                    ApplyDisplay("power source changed");
                }, null);
            }
        }

        static string SensorText(int temp, int rpm)
        {
            string t = temp > 0 ? temp + " °C" : "? °C";
            string f = rpm < 0 ? "?" : rpm == 0 ? L.T("fan stopped", "ventilateur arrêté") : rpm + L.T(" RPM", " tr/min");
            return t + "  ·  " + f;
        }

        /// Lowest refresh rate on battery, highest on AC (only when the option is on).
        /// Never while the screen is off (modern standby): changing the display mode then may leave the
        /// panel black on wake. The change is deferred until the screen is back on.
        void ApplyDisplay(string reason = "")
        {
            if (!settings.AutoHz) return;
            bool battery = SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline;
            if (displayWatch != null && !displayWatch.IsOn)
            {
                if (!displayPending) Program.Log("display: change deferred, screen is off (" + (battery ? "battery" : "AC") + ", " + reason + ")");
                displayPending = true;
                return;
            }
            displayPending = false;
            try
            {
                int before = Display.Current();
                int set = Display.ApplyForPower(battery);
                if (set > 0)
                {
                    Program.Log("display: " + before + " Hz -> " + set + " Hz (" + (battery ? "battery" : "AC") + ", " + reason + ")");
                    SetUi();
                }
            }
            catch (Exception ex) { Program.Log("display: change failed: " + ex.Message); }
        }

        void OnDisplayState(int s)
        {
            Program.Log("screen " + (s == 0 ? "off" : s == 1 ? "on" : s == 2 ? "dimmed" : "state " + s));
            if (s == 1 && displayPending)
            {
                // give the panel a moment to settle after waking before switching modes
                var t = new System.Windows.Forms.Timer { Interval = 2000 };
                t.Tick += (o, a) => { t.Stop(); t.Dispose(); ApplyDisplay("screen back on"); };
                t.Start();
            }
        }

        void RestartToFirmware()
        {
            var answer = MessageBox.Show(
                L.T("Restart now and open the BIOS / UEFI settings?\n\nSave your work first: the PC restarts immediately.",
                    "Redémarrer maintenant et ouvrir les réglages du BIOS / UEFI ?\n\nEnregistrez votre travail : le PC redémarre immédiatement."),
                "V3 Power Mode", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (answer != DialogResult.OK) return;
            try
            {
                var psi = new ProcessStartInfo("shutdown.exe", "/r /fw /t 0") { UseShellExecute = false, CreateNoWindow = true };
                using (var p = Process.Start(psi))
                {
                    p.WaitForExit(5000);
                    if (p.HasExited && p.ExitCode != 0)
                        Balloon(L.T("Error", "Erreur"), "shutdown /r /fw: " + p.ExitCode, ToolTipIcon.Error);
                }
            }
            catch (Exception ex) { Balloon(L.T("Error", "Erreur"), ex.Message, ToolTipIcon.Error); }
        }

        void Balloon(string title, string text, ToolTipIcon icon)
        {
            tray.BalloonTipTitle = title; tray.BalloonTipText = text; tray.BalloonTipIcon = icon;
            tray.ShowBalloonTip(5000);
        }

        protected override void ExitThreadCore()
        {
            if (exitWait != null) exitWait.Unregister(null);
            if (exitEvent != null) exitEvent.Dispose();
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            if (displayWatch != null) displayWatch.Dispose();
            poll.Stop();
            tray.Visible = false;
            tray.Dispose();
            Ec.Shutdown();
            base.ExitThreadCore();
        }

        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

        static GraphicsPath RoundRect(float x, float y, float w, float h, float r)
        {
            var p = new GraphicsPath();
            float d = r * 2;
            p.AddArc(x, y, d, d, 180, 90);
            p.AddArc(x + w - d, y, d, d, 270, 90);
            p.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            p.AddArc(x, y + h - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        /// Draws the icon of a mode on a 32-unit grid scaled to sz pixels: a full rounded square in the
        /// mode's colour with a bold white pictogram (moon, level seesaw, lightning bolt, question mark).
        static void DrawModeIcon(Graphics g, int mode, float sz)
        {
            var state = g.Save();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.ScaleTransform(sz / 32f, sz / 32f);
            using (var bg = new SolidBrush(Colors[mode]))
            using (var box = RoundRect(0, 0, 32, 32, 8))
                g.FillPath(bg, box);
            var w = Brushes.White;
            switch (mode)
            {
                case 1: // silent: dim crescent moon
                    using (var moon = new SolidBrush(Color.FromArgb(195, 202, 212))) g.FillEllipse(moon, 4.5f, 7f, 20, 20);
                    using (var cut = new SolidBrush(Colors[1])) g.FillEllipse(cut, 12f, 3.5f, 17, 17);
                    break;
                case 2: // balanced: level beam on a pivot
                    using (var beam = RoundRect(3.5f, 10f, 25f, 5f, 2.5f)) g.FillPath(w, beam);
                    var pivot = new[] { new PointF(16, 14), new PointF(8.5f, 26.5f), new PointF(23.5f, 26.5f) };
                    g.FillPolygon(w, pivot);
                    using (var pen = new Pen(Color.White, 1.5f) { LineJoin = LineJoin.Round }) g.DrawPolygon(pen, pivot);
                    break;
                case 3: // performance: big lightning bolt
                    var bolt = new[] { new PointF(19, 2.5f), new PointF(6.5f, 18), new PointF(14.5f, 18),
                                       new PointF(12, 29.5f), new PointF(25.5f, 13), new PointF(17.5f, 13) };
                    g.FillPolygon(w, bolt);
                    using (var pen = new Pen(Color.White, 1.2f) { LineJoin = LineJoin.Round }) g.DrawPolygon(pen, bolt);
                    break;
                default: // unknown
                    using (var f = new Font("Segoe UI Black", 22, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                        g.DrawString("?", f, w, new RectangleF(0, 1, 32, 32), sf);
                    break;
            }
            g.Restore(state);
        }

        static Icon MakeIcon(int mode)
        {
            int sz = SystemInformation.SmallIconSize.Width * 2; // crisp on HiDPI screens
            if (sz < 32) sz = 32;
            using (var bmp = new Bitmap(sz, sz))
            using (var g = Graphics.FromImage(bmp))
            {
                DrawModeIcon(g, mode, sz);
                IntPtr h = bmp.GetHicon();
                var ic = (Icon)Icon.FromHandle(h).Clone();
                DestroyIcon(h);
                return ic;
            }
        }

        static Image BulletImage(int mode)
        {
            var bmp = new Bitmap(16, 16);
            using (var g = Graphics.FromImage(bmp)) DrawModeIcon(g, mode, 16);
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
                        var s = Ec.ReadSensors();
                        Console.WriteLine("backend=" + Ec.BackendName + " mode=" + Ec.GetMode() +
                            " cpu_fan=" + s.CpuFan + " sys_fan=" + s.SysFan + " cpu_temp=" + s.CpuTemp + " sys_temp=" + s.SysTemp +
                            " display=" + Display.Current() + "Hz (" + string.Join("/", Display.Frequencies()) + ")");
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
                // retry for a few seconds: right after an update or at logon, the previous driver
                // instance may still be unloading
                for (int attempt = 1; ; attempt++)
                {
                    try { Ec.Init(); break; }
                    catch (Exception ex)
                    {
                        Log("init attempt " + attempt + ": " + ex.Message.Replace("\n", " | "));
                        if (attempt < 15) { Thread.Sleep(2000); continue; }
                        MessageBox.Show(ex.Message, "V3 Power Mode", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return 1;
                    }
                }
                Application.Run(new TrayApp());
            }
            return 0;
        }

        [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);

        /// Appends to %APPDATA%\V3PowerMode\V3PowerMode.log (previous file kept as .old past ~256 KB)
        public static void Log(string msg)
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "V3PowerMode");
                Directory.CreateDirectory(dir);
                string f = Path.Combine(dir, "V3PowerMode.log");
                if (File.Exists(f) && new FileInfo(f).Length > 262144)
                {
                    string old = f + ".old";
                    if (File.Exists(old)) File.Delete(old);
                    File.Move(f, old);
                }
                File.AppendAllText(f, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg + Environment.NewLine);
            }
            catch { }
        }
    }
}
