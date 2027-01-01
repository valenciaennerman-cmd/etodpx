using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Etodpx.AdBlock;
using Etodpx.Engine;

namespace Etodpx.Terminal
{
    internal static class Terminal
    {
        private sealed class IsolatedPolicy : IDnsPolicy
        {
            public void Apply(DomainRules rules) { }
            public void Restore() { }
        }

        private struct GlyphSet
        {
            public string Bar;
            public string OnStatus;
            public string OffStatus;
            public string TrackSix;
            public string ThumbTwo;
            public string ToggleDesc;
            public string BgDesc;
            public string QuitDesc;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct COORD
        {
            public short X;
            public short Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SMALL_RECT
        {
            public short Left;
            public short Top;
            public short Right;
            public short Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CONSOLE_SCREEN_BUFFER_INFO
        {
            public COORD dwSize;
            public COORD dwCursorPosition;
            public ushort wAttributes;
            public SMALL_RECT srWindow;
            public COORD dwMaximumWindowSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CONSOLE_CURSOR_INFO
        {
            public uint dwSize;
            [MarshalAs(UnmanagedType.Bool)]
            public bool bVisible;
        }

        // Win32 CONSOLE_FONT_INFOEX: 4 + 4 + 4 + 4 + 4 + (32 * 2) = 84 bayt
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct CONSOLE_FONT_INFOEX
        {
            public uint cbSize;
            public uint nFont;
            public COORD dwFontSize;
            public uint FontFamily;
            public uint FontWeight;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string FaceName;
        }

        private delegate bool ConsoleCtrlDelegate(int ctrlType);

        private const int SW_HIDE = 0;
        private const int SW_SHOW = 5;
        private const int STD_OUTPUT_HANDLE = -11;
        private const uint GENERIC_READ_WRITE = 0xC0000000u;
        private const uint FILE_SHARE_READ_WRITE = 0x00000003u;
        private const uint OPEN_EXISTING = 3u;
        private const uint ENABLE_VIRTUAL_TERMINAL_PROCESSING = 0x0004u;
        private const uint CP_UTF8 = 65001u;
        private const uint TMPF_TRUETYPE = 0x04u;
        private const uint FF_MODERN_FIXED_TRUETYPE = 54u; // FF_MODERN (48) | FIXED_PITCH (1) | TMPF_TRUETYPE (4) -> 54 (0x36)
        private const uint FW_NORMAL = 400u;
        private const uint CONSOLE_FONT_INFOEX_SIZE = 84u;
        private const int WRITE_CONSOLE_CHUNK_CHARS = 8192;

        // Birebir 7 satir x 53 sutunorsel geometri sabitleri:
        // "│  " [3] + " 1 " [3] + "  " [2] + etiket+bosluk [15+13=28] + durum [6] + "   " [3] + surgu [8] = 53 sutun
        // "│  " [3] + "1 Aç/Kapat    2 Aç/Kapat    B Arka Plan    Q Çıkış" [50] = 53 sutun
        private const int BlockRows = 7;
        private const int BlockCols = 53;
        private const int LabelAndGapWidth = 28;
        private const int StatusColumnWidth = 6;
        private const string SliderGap = "   ";
        private const string RedirectedLeftMargin = "       ";

        // 24-bit ANSI monokrom renk paleti (#121316 koyu mat antrasit zemin uzeri)
        private const string AnsiBgCanvas = "\x1b[48;2;18;19;22m";
        private const string AnsiFgBar = "\x1b[38;2;82;88;102m";          // #525866
        private const string AnsiFgTitle = "\x1b[38;2;243;244;246m";      // #F3F4F6
        private const string AnsiBadge = "\x1b[48;2;156;163;175m\x1b[38;2;18;19;22m"; // BG #9CA3AF, FG #121316
        private const string AnsiFgLabel = "\x1b[38;2;209;213;219m";      // #D1D5DB
        private const string AnsiFgOnText = "\x1b[38;2;243;244;246m";     // #F3F4F6
        private const string AnsiFgOnTrack = "\x1b[38;2;75;85;99m";       // #4B5563
        private const string AnsiFgOnThumb = "\x1b[38;2;229;231;235m";    // #E5E7EB
        private const string AnsiFgOffText = "\x1b[38;2;107;114;128m";    // #6B7280
        private const string AnsiFgOffThumb = "\x1b[38;2;209;213;219m";   // #D1D5DB
        private const string AnsiFgOffTrack = "\x1b[38;2;55;65;81m";      // #374151
        private const string AnsiFgHintKey = "\x1b[38;2;243;244;246m";    // #F3F4F6
        private const string AnsiFgHintDesc = "\x1b[38;2;139;146;158m";   // #8B929E
        private const string AnsiEraseToEol = "\x1b[48;2;18;19;22m\x1b[K";

        private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);
        private static readonly string Dir = AppDomain.CurrentDomain.BaseDirectory;
        private static readonly object StateLock = new object();
        private static readonly ConsoleCtrlDelegate CtrlHandler = OnConsoleCtrl;

        private static DpiEngine _dpi;
        private static AdBlocker _ads;
        private static BlocklistManager _lists;
        private static bool _isolated;
        private static bool _simulatedDpi;
        private static bool _consoleDetached;
        private static IntPtr _hiddenConsoleHwnd;
        private static volatile string _notice;
        private static NotifyIcon _tray;

        private static bool _interactivePrepared;
        private static IntPtr _hConOut;
        private static bool _ownsConOutHandle;
        private static bool _vtEnabled;
        private static bool _unicodeGlyphsSupported = true;
        private static bool _hasSavedOutMode;
        private static uint _savedOutMode;
        private static bool _hasSavedOutputCp;
        private static uint _savedOutputCp;
        private static uint _initialProcessOutputCp;
        private static bool _hasSavedCursorInfo;
        private static CONSOLE_CURSOR_INFO _savedCursorInfo;
        private static bool _hasSavedFont;
        private static bool _changedFont;
        private static CONSOLE_FONT_INFOEX _savedFont;
        private static int _lastWinCols = -1;
        private static int _lastWinRows = -1;

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern bool FreeConsole();

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern bool AllocConsole();

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern IntPtr GetConsoleWindow();

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern uint GetConsoleProcessList(uint[] lpdwProcessList, uint dwProcessCount);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool SetConsoleCtrlHandler(ConsoleCtrlDelegate handlerRoutine, bool add);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr GetStdHandle(int nStdHandle);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern uint GetConsoleOutputCP();

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool SetConsoleOutputCP(uint wCodePageID);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool GetCurrentConsoleFontEx(
            IntPtr hConsoleOutput,
            [MarshalAs(UnmanagedType.Bool)] bool bMaximumWindow,
            ref CONSOLE_FONT_INFOEX lpConsoleCurrentFontEx);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool SetCurrentConsoleFontEx(
            IntPtr hConsoleOutput,
            [MarshalAs(UnmanagedType.Bool)] bool bMaximumWindow,
            ref CONSOLE_FONT_INFOEX lpConsoleCurrentFontEx);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool GetConsoleScreenBufferInfo(
            IntPtr hConsoleOutput,
            out CONSOLE_SCREEN_BUFFER_INFO lpConsoleScreenBufferInfo);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool GetConsoleCursorInfo(
            IntPtr hConsoleOutput,
            out CONSOLE_CURSOR_INFO lpConsoleCursorInfo);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool SetConsoleCursorInfo(
            IntPtr hConsoleOutput,
            ref CONSOLE_CURSOR_INFO lpConsoleCursorInfo);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool SetConsoleCursorPosition(
            IntPtr hConsoleOutput,
            COORD dwCursorPosition);

        [DllImport("kernel32.dll", EntryPoint = "WriteConsoleW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool WriteConsoleW(
            IntPtr hConsoleOutput,
            string lpBuffer,
            uint nNumberOfCharsToWrite,
            out uint lpNumberOfCharsWritten,
            IntPtr lpReserved);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [STAThread]
        private static int Main(string[] args)
        {
            // 1) Gizli cokme bekcisi kipi (--koruyucu <parentPid>):
            // Mutex, DpiEngine, WinForms veya kural listesi yuklemeden dogrudan %0 CPU kernel beklemesine gecer.
            if (args != null && args.Length >= 2 && args[0] == "--koruyucu")
            {
                return RunGuardianCli(args);
            }

            // Ana surec icin erken kapanis bildirimi onceligi (0x3FF > bekcinin 0x100 onceligi).
            try { Win32HandleIsolation.SetProcessShutdownParameters(0x3FFu, 0u); }
            catch { }

            // Console.OutputEncoding atamasi Win32 SetConsoleOutputCP(65001) cagiracagi icin
            // kullanicinin mevcut PowerShell/CMD cikti kod sayfasini (orn. CP857) ONCEDEN sakla.
            try { _initialProcessOutputCp = GetConsoleOutputCP(); }
            catch { _initialProcessOutputCp = 0u; }

            try { Console.OutputEncoding = new UTF8Encoding(false); }
            catch { }

            _lists = new BlocklistManager(Dir);

            bool restore = false;
            bool updateOnly = false;
            string updateUrl = null;
            string testHkcu = null;
            string testJournalDir = null;

            if (args != null && args.Length > 0)
            {
                if (args.Length == 1 && args[0] == "--izole")
                {
                    _isolated = true;
                }
                else if (args.Length == 1 && args[0] == "--geri-al")
                {
                    restore = true;
                }
                else if ((args.Length == 1 || args.Length == 2) &&
                         (args[0] == "--guncelle" || args[0] == "--liste-guncelle"))
                {
                    updateOnly = true;
                    if (args.Length == 2) updateUrl = args[1];
                }
                else if (args.Length == 4 && args[0] == "--test-hkcu" && args[2] == "--test-gunluk")
                {
                    // Yalnizca regresyon testi: uretim zinciri (menu, AdBlocker, bekci) HKLM yerine
                    // HKCU\Software altindaki izole anahtarla ve rastgele portla calisir.
                    testHkcu = args[1];
                    testJournalDir = args[3];
                }
                else
                {
                    Console.WriteLine("Kullanım: etodpx-terminal.exe [--izole | --geri-al | --guncelle [light | pro | ultimate | https://...]]");
                    return 2;
                }
            }

            try
            {
                if (updateOnly)
                {
                    BlocklistUpdateResult res = _lists.Update(updateUrl);
                    Console.WriteLine("Reklam listesi güncellendi: {0} kural.",
                        res.Metadata.BlockCount.ToString(CultureInfo.InvariantCulture));
                    return 0;
                }

                if (_isolated)
                {
                    return Run(new IsolatedPolicy(), null, 0, null);
                }

                if (testHkcu != null)
                {
                    return Run(NativeNrptPolicy.CreateForTesting(testHkcu, true, null), null, 0, testJournalDir);
                }

                using (WindowsIdentity id = WindowsIdentity.GetCurrent())
                {
                    if (!new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator))
                        throw new InvalidOperationException("Yönetici olarak çalıştır veya --izole kullan.");
                }

                bool first;
                using (var mutex = new Mutex(true, @"Global\etodpx-single-instance", out first))
                {
                    if (!first) throw new InvalidOperationException("EtoDPX zaten çalışıyor.");

                    var policy = new NativeNrptPolicy();
                    if (restore)
                    {
                        string msg;
                        AdBlocker.RecoverIfNeeded(policy, Dir, true, out msg);
                        Console.WriteLine("EtoDPX DNS kuralları temizlendi.");
                        return 0;
                    }

                    string startupNotice = null;
                    try
                    {
                        string recoveredMsg;
                        if (AdBlocker.RecoverIfNeeded(policy, Dir, false, out recoveredMsg))
                            startupNotice = recoveredMsg;
                    }
                    catch (Exception ex)
                    {
                        startupNotice = ex.Message;
                    }

                    return Run(policy, startupNotice, 53, Dir);
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Hata: " + ex.Message);
                return 1;
            }
        }

        private static int RunGuardianCli(string[] args)
        {
            int parentPid;
            if (!int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out parentPid) || parentPid <= 0)
                return 2;

            string sessionToken = null;
            string testHkcu = null;
            string journalDir = Dir;

            for (int i = 2; i < args.Length; i++)
            {
                if (args[i] == "--oturum" && i + 1 < args.Length)
                {
                    sessionToken = args[++i];
                }
                else if (args[i] == "--test-hkcu" && i + 1 < args.Length)
                {
                    testHkcu = args[++i];
                }
                else if (args[i] == "--test-gunluk" && i + 1 < args.Length)
                {
                    journalDir = args[++i];
                }
                else
                {
                    return 2;
                }
            }

            INrptPolicyBackend backend;
            if (!string.IsNullOrEmpty(testHkcu))
            {
                backend = NativeNrptPolicy.CreateForTesting(testHkcu, true, null);
            }
            else
            {
                backend = new NativeNrptPolicy();
            }

            return NrptCrashGuardian.RunGuardianMain(parentPid, sessionToken, backend, journalDir);
        }

        private static int Run(IDnsPolicy policy, string initialNotice, int port, string journalDir)
        {
            _notice = initialNotice;

            SystemDnsUpstream upstream = _isolated ? null : new SystemDnsUpstream();
            string exePath = _isolated ? null : Assembly.GetExecutingAssembly().Location;

            AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
            try { SetConsoleCtrlHandler(CtrlHandler, true); } catch { }

            // Uygulama baslar baslamaz (hem konsol hem tepsi kipinde) ayri arka plan STA Win32 mesaj dongusunu baslat.
            using (var lifecyclePump = new LifecycleMessagePump(OnPowerBroadcastResume, EmergencyCleanup))
            {
                try
                {
                    using (upstream)
                    using (_dpi = new DpiEngine(Config.Load(Path.Combine(Dir, "etodpx.conf"))))
                    using (_ads = new AdBlocker(policy, port, upstream, journalDir, !_isolated, exePath))
                    {
                        _dpi.Fault += Notify;
                        _ads.Fault += Notify;

                        while (true)
                        {
                            bool outputInteractive = !Console.IsOutputRedirected;
                            bool inputInteractive = !Console.IsInputRedirected;
                            bool oldTreatCtrlC = false;
                            if (inputInteractive && outputInteractive)
                            {
                                try
                                {
                                    oldTreatCtrlC = Console.TreatControlCAsInput;
                                    Console.TreatControlCAsInput = true;
                                }
                                catch { inputInteractive = false; }
                            }

                            if (outputInteractive)
                            {
                                EnterInteractiveConsole();
                            }

                            bool moveToTray;
                            try
                            {
                                moveToTray = MenuLoop(inputInteractive, outputInteractive);
                            }
                            finally
                            {
                                if (outputInteractive)
                                {
                                    LeaveInteractiveConsole();
                                }
                                if (inputInteractive && outputInteractive)
                                {
                                    try { Console.TreatControlCAsInput = oldTreatCtrlC; } catch { }
                                }
                            }

                            if (!moveToTray)
                                break;

                            bool returnToConsole = RunBackgroundTray();
                            if (!returnToConsole)
                                break;

                            RestoreConsoleFromTray();
                        }

                        EmergencyCleanup();
                    }
                }
                finally
                {
                    try { SetConsoleCtrlHandler(CtrlHandler, false); } catch { }
                    AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
                    _ads = null;
                    _dpi = null;
                }
            }
            return 0;
        }

        private static bool MenuLoop(bool inputInteractive, bool outputInteractive)
        {
            bool shouldRender = true;
            while (true)
            {
                if (shouldRender) RenderScreen(outputInteractive);
                shouldRender = true;

                int key;
                try
                {
                    if (inputInteractive)
                    {
                        if (outputInteractive)
                        {
                            while (!Console.KeyAvailable)
                            {
                                int curCols, curRows;
                                GetWindowDimensions(out curCols, out curRows);
                                if (curCols != _lastWinCols || curRows != _lastWinRows)
                                {
                                    RenderScreen(true);
                                }
                                Thread.Sleep(60);
                            }
                        }
                        key = Console.ReadKey(true).KeyChar;
                    }
                    else
                    {
                        key = Console.Read();
                    }
                }
                catch (InvalidOperationException)
                {
                    key = Console.Read();
                }

                if (key == '\r' || key == '\n')
                {
                    shouldRender = false;
                    continue;
                }

                if (key < 0 || key == 3 || key == 'q' || key == 'Q')
                {
                    if (TryStopAll() || !inputInteractive) return false;
                }
                else if (inputInteractive && outputInteractive && (key == 'b' || key == 'B'))
                {
                    return true;
                }
                else if (key == '1' || key == '2')
                {
                    _notice = null;
                    Toggle(key);
                    if (inputInteractive)
                    {
                        DrainBufferedInteractiveKeys();
                    }
                }
                else
                {
                    shouldRender = false;
                }
            }
        }

        private static void DrainBufferedInteractiveKeys()
        {
            try
            {
                while (Console.KeyAvailable)
                {
                    Console.ReadKey(true);
                }
            }
            catch
            {
            }
        }

        // Aktif konsol ekran tamponunu CONOUT$ uzerinden acar, Raster font varsa TrueType fonta gecirir,
        // UTF-8 cikti kod sayfasini ve Virtual Terminal kipini etkinlestirir.
        private static void EnterInteractiveConsole()
        {
            _vtEnabled = false;
            _unicodeGlyphsSupported = true;
            _hasSavedOutMode = false;
            _hasSavedOutputCp = false;
            _hasSavedCursorInfo = false;
            _hasSavedFont = false;
            _changedFont = false;
            _ownsConOutHandle = false;
            _hConOut = IntPtr.Zero;
            _lastWinCols = -1;
            _lastWinRows = -1;

            try
            {
                uint cp = _initialProcessOutputCp != 0u ? _initialProcessOutputCp : GetConsoleOutputCP();
                if (cp != 0u)
                {
                    _savedOutputCp = cp;
                    _hasSavedOutputCp = true;
                }
                SetConsoleOutputCP(CP_UTF8);
                Console.OutputEncoding = new UTF8Encoding(false);
                _initialProcessOutputCp = 0u;
            }
            catch { }

            try
            {
                IntPtr hOpened = CreateFileW(
                    "CONOUT$",
                    GENERIC_READ_WRITE,
                    FILE_SHARE_READ_WRITE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    0u,
                    IntPtr.Zero);
                if (hOpened != IntPtr.Zero && hOpened != INVALID_HANDLE_VALUE)
                {
                    _hConOut = hOpened;
                    _ownsConOutHandle = true;
                }
                else
                {
                    _hConOut = GetStdHandle(STD_OUTPUT_HANDLE);
                }
            }
            catch
            {
                try { _hConOut = GetStdHandle(STD_OUTPUT_HANDLE); }
                catch { _hConOut = IntPtr.Zero; }
            }

            if (_hConOut != IntPtr.Zero && _hConOut != INVALID_HANDLE_VALUE)
            {
                EnsureTrueTypeConsoleFont(_hConOut);

                try
                {
                    CONSOLE_CURSOR_INFO ci;
                    if (GetConsoleCursorInfo(_hConOut, out ci))
                    {
                        _savedCursorInfo = ci;
                        _hasSavedCursorInfo = true;
                        ci.bVisible = false;
                        SetConsoleCursorInfo(_hConOut, ref ci);
                    }
                }
                catch { }

                try
                {
                    uint mode;
                    if (GetConsoleMode(_hConOut, out mode))
                    {
                        _savedOutMode = mode;
                        _hasSavedOutMode = true;
                        if ((mode & ENABLE_VIRTUAL_TERMINAL_PROCESSING) != 0u ||
                            SetConsoleMode(_hConOut, mode | ENABLE_VIRTUAL_TERMINAL_PROCESSING))
                        {
                            _vtEnabled = true;
                        }
                    }
                }
                catch
                {
                    _vtEnabled = false;
                }
            }

            _interactivePrepared = true;

            if (_vtEnabled)
            {
                WriteConOut("\x1b[?25l" + AnsiBgCanvas + "\x1b[2J\x1b[H");
            }
            else
            {
                try
                {
                    Console.BackgroundColor = ConsoleColor.Black;
                    Console.ForegroundColor = ConsoleColor.Gray;
                    Console.Clear();
                }
                catch { }
            }
        }

        private static void EnsureTrueTypeConsoleFont(IntPtr hOut)
        {
            var cur = new CONSOLE_FONT_INFOEX();
            cur.cbSize = CONSOLE_FONT_INFOEX_SIZE;

            if (!GetCurrentConsoleFontEx(hOut, false, ref cur))
            {
                // ConPTY / Windows Terminal gibi sanal tamponlarda GetCurrentConsoleFontEx desteklenmeyebilir;
                // bu ortamlarda DirectWrite her zaman TrueType Unicode kullanir.
                _unicodeGlyphsSupported = true;
                return;
            }

            _savedFont = cur;
            _hasSavedFont = true;

            bool initiallyTrueType = IsUsableTrueTypeFont(cur);
            bool heightTooSmall = cur.dwFontSize.Y > 0 && cur.dwFontSize.Y < 18;

            if (!initiallyTrueType || heightTooSmall)
            {
                string[] candidates = { "Cascadia Mono", "Consolas", "Lucida Console" };
                for (int i = 0; i < candidates.Length; i++)
                {
                    var req = new CONSOLE_FONT_INFOEX();
                    req.cbSize = CONSOLE_FONT_INFOEX_SIZE;
                    req.nFont = 0u;
                    req.dwFontSize.X = 0;
                    req.dwFontSize.Y = 20;
                    req.FontFamily = FF_MODERN_FIXED_TRUETYPE;
                    req.FontWeight = FW_NORMAL;
                    req.FaceName = candidates[i];

                    if (!SetCurrentConsoleFontEx(hOut, false, ref req))
                        continue;

                    _changedFont = true;

                    var verify = new CONSOLE_FONT_INFOEX();
                    verify.cbSize = CONSOLE_FONT_INFOEX_SIZE;
                    if (!GetCurrentConsoleFontEx(hOut, false, ref verify))
                        break;

                    if (IsUsableTrueTypeFont(verify))
                    {
                        // Ilk aday ("Cascadia Mono") sistemde kurulu degilse GDI baska bir font secebilir;
                        // o durumda dogrudan Windows'ta yerlesik gelen "Consolas" adayini ata.
                        if (i == 0 && verify.FaceName.IndexOf("Cascadia", StringComparison.OrdinalIgnoreCase) < 0)
                            continue;

                        _unicodeGlyphsSupported = true;
                        return;
                    }
                }
            }

            var finalFont = new CONSOLE_FONT_INFOEX();
            finalFont.cbSize = CONSOLE_FONT_INFOEX_SIZE;
            if (GetCurrentConsoleFontEx(hOut, false, ref finalFont))
            {
                if (IsUsableTrueTypeFont(finalFont))
                {
                    _unicodeGlyphsSupported = true;
                }
                else
                {
                    // ConPTY altinda bos FaceName donuyorsa WT_SESSION TrueType destekler;
                    // gercek conhost Raster ("Terminal") fontta kilitli kalmissa temiz ASCII geri donusu aktif edilir.
                    string wtSession = Environment.GetEnvironmentVariable("WT_SESSION");
                    bool isConPty = !string.IsNullOrEmpty(wtSession) &&
                                    !string.Equals((finalFont.FaceName ?? string.Empty).Trim(), "Terminal", StringComparison.OrdinalIgnoreCase);
                    _unicodeGlyphsSupported = isConPty;
                }
            }
            else
            {
                _unicodeGlyphsSupported = true;
            }
        }

        private static bool IsUsableTrueTypeFont(CONSOLE_FONT_INFOEX info)
        {
            if ((info.FontFamily & TMPF_TRUETYPE) == 0u)
                return false;
            string face = (info.FaceName ?? string.Empty).Trim();
            if (face.Length == 0)
                return false;
            if (string.Equals(face, "Terminal", StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }

        private static void LeaveInteractiveConsole()
        {
            if (!_interactivePrepared) return;
            _interactivePrepared = false;

            IntPtr hOut = _hConOut;
            bool validHandle = hOut != IntPtr.Zero && hOut != INVALID_HANDLE_VALUE;

            if (_vtEnabled)
            {
                WriteConOut("\x1b[0m\x1b[?25h\x1b[2J\x1b[H");
                if (validHandle && _hasSavedOutMode)
                {
                    try { SetConsoleMode(hOut, _savedOutMode); }
                    catch { }
                }
            }
            else
            {
                try
                {
                    Console.ResetColor();
                    Console.Clear();
                }
                catch { }
            }

            if (validHandle && _hasSavedFont && _changedFont)
            {
                try
                {
                    CONSOLE_FONT_INFOEX restoreFont = _savedFont;
                    restoreFont.cbSize = CONSOLE_FONT_INFOEX_SIZE;
                    SetCurrentConsoleFontEx(hOut, false, ref restoreFont);
                }
                catch { }
            }

            if (validHandle && _hasSavedCursorInfo)
            {
                try
                {
                    CONSOLE_CURSOR_INFO ci = _savedCursorInfo;
                    SetConsoleCursorInfo(hOut, ref ci);
                }
                catch { }
            }

            if (_hasSavedOutputCp && _savedOutputCp != 0u)
            {
                try { SetConsoleOutputCP(_savedOutputCp); }
                catch { }
            }

            if (_ownsConOutHandle && validHandle)
            {
                try { CloseHandle(hOut); }
                catch { }
            }

            _hConOut = IntPtr.Zero;
            _ownsConOutHandle = false;
            _vtEnabled = false;
            _hasSavedOutMode = false;
            _hasSavedFont = false;
            _changedFont = false;
            _lastWinCols = -1;
            _lastWinRows = -1;
        }

        // Kod sayfasindan bagimsiz dogrudan UTF-16 WriteConsoleW yazici (8192 karakterlik guvenli parcalar).
        private static void WriteConOut(string text)
        {
            if (string.IsNullOrEmpty(text)) return;

            IntPtr hOut = _hConOut;
            if (hOut != IntPtr.Zero && hOut != INVALID_HANDLE_VALUE)
            {
                int offset = 0;
                int total = text.Length;
                while (offset < total)
                {
                    int chunkLen = Math.Min(WRITE_CONSOLE_CHUNK_CHARS, total - offset);
                    string chunk = (offset == 0 && chunkLen == total)
                        ? text
                        : text.Substring(offset, chunkLen);
                    uint written;
                    if (!WriteConsoleW(hOut, chunk, (uint)chunkLen, out written, IntPtr.Zero))
                    {
                        try
                        {
                            Console.Out.Write(chunk);
                            Console.Out.Flush();
                        }
                        catch { }
                    }
                    offset += chunkLen;
                }
                return;
            }

            try
            {
                Console.Out.Write(text);
                Console.Out.Flush();
            }
            catch { }
        }

        private static GlyphSet GetGlyphs(bool useUnicode)
        {
            if (useUnicode)
            {
                return new GlyphSet
                {
                    Bar = "\u2502",
                    OnStatus = "AÇIK",
                    OffStatus = "KAPALI",
                    TrackSix = "\u2591\u2591\u2591\u2591\u2591\u2591",
                    ThumbTwo = "\u2588\u2588",
                    ToggleDesc = " Aç/Kapat    ",
                    BgDesc = " Arka Plan    ",
                    QuitDesc = " Çıkış"
                };
            }

            return new GlyphSet
            {
                Bar = "|",
                OnStatus = "ACIK",
                OffStatus = "KAPALI",
                TrackSix = "......",
                ThumbTwo = "##",
                ToggleDesc = " Ac/Kapat    ",
                BgDesc = " Arka Plan    ",
                QuitDesc = " Cikis"
            };
        }

        private static string FoldToAsciiIfRaster(string text, bool useUnicode)
        {
            if (useUnicode || string.IsNullOrEmpty(text)) return text;
            var sb = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                switch (c)
                {
                    case 'ç': sb.Append('c'); break;
                    case 'Ç': sb.Append('C'); break;
                    case 'ğ': sb.Append('g'); break;
                    case 'Ğ': sb.Append('G'); break;
                    case 'ı': sb.Append('i'); break;
                    case 'İ': sb.Append('I'); break;
                    case 'ö': sb.Append('o'); break;
                    case 'Ö': sb.Append('O'); break;
                    case 'ş': sb.Append('s'); break;
                    case 'Ş': sb.Append('S'); break;
                    case 'ü': sb.Append('u'); break;
                    case 'Ü': sb.Append('U'); break;
                    default: sb.Append(c <= '\u007F' ? c : '?'); break;
                }
            }
            return sb.ToString();
        }

        private static void GetWindowDimensions(out int winCols, out int winRows)
        {
            winCols = 120;
            winRows = 30;
            CONSOLE_SCREEN_BUFFER_INFO csbi;
            if (_hConOut != IntPtr.Zero && _hConOut != INVALID_HANDLE_VALUE &&
                GetConsoleScreenBufferInfo(_hConOut, out csbi))
            {
                int w = csbi.srWindow.Right - csbi.srWindow.Left + 1;
                int h = csbi.srWindow.Bottom - csbi.srWindow.Top + 1;
                if (w > 0) winCols = w;
                if (h > 0) winRows = h;
                return;
            }

            try
            {
                if (Console.WindowWidth > 0) winCols = Console.WindowWidth;
                if (Console.WindowHeight > 0) winRows = Console.WindowHeight;
            }
            catch { }
        }

        private static void ComputeCenteredMargins(int winCols, int winRows, out int topPad, out int leftPad)
        {
            topPad = winRows >= (BlockRows + 4)
                ? Math.Max(2, (winRows - BlockRows) / 2)
                : Math.Max(0, (winRows - BlockRows) / 2);

            leftPad = winCols >= (BlockCols + 8)
                ? Math.Max(4, (winCols - BlockCols) / 2)
                : Math.Max(0, (winCols - BlockCols) / 2);
        }

        private static bool IsDpiOn()
        {
            return _isolated ? _simulatedDpi : (_dpi != null && _dpi.IsRunning);
        }

        private static bool IsAdOn()
        {
            return _ads != null && _ads.IsRunning;
        }

        private static string GetSingleLineStatusNote(out bool isAlert)
        {
            isAlert = false;
            string raw = _notice;
            if (!string.IsNullOrEmpty(raw))
            {
                isAlert = true;
                return SanitizeSingleLine(raw);
            }

            if (_ads != null && _ads.Pending && !_ads.IsRunning)
            {
                isAlert = true;
                return "Uyarı: DNS geri alma tamamlanmadı (tekrar denemek için 2 veya Q).";
            }

            if (_isolated && _ads != null && _ads.IsRunning)
            {
                return "İzole test portu: 127.0.0.1:" + _ads.Port.ToString(CultureInfo.InvariantCulture);
            }

            return null;
        }

        private static string SanitizeSingleLine(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            return text.Replace("\r", " ").Replace("\n", " ").Trim();
        }

        private static string BuildPlainFeatureRow(string leftPadStr, GlyphSet g, string keyNumber, string label, bool isOn)
        {
            string status = isOn ? g.OnStatus : g.OffStatus;
            string slider = isOn ? (g.TrackSix + g.ThumbTwo) : (g.ThumbTwo + g.TrackSix);
            return leftPadStr + g.Bar + "  " + " " + keyNumber + " " + "  " +
                   label.PadRight(LabelAndGapWidth) +
                   status.PadLeft(StatusColumnWidth) +
                   SliderGap + slider;
        }

        private static void RenderScreen(bool outputInteractive)
        {
            bool dpiOn = IsDpiOn();
            bool adOn = IsAdOn();
            bool isAlert;
            string note = GetSingleLineStatusNote(out isAlert);

            if (!outputInteractive)
            {
                RenderRedirectedPlain(dpiOn, adOn, note);
                return;
            }

            note = FoldToAsciiIfRaster(note, _unicodeGlyphsSupported);
            if (_vtEnabled)
            {
                RenderVtMonochrome(dpiOn, adOn, note, isAlert);
            }
            else
            {
                RenderLegacyConsoleColor(dpiOn, adOn, note, isAlert);
            }
        }

        // Standart cikti yonlendirildiginde (birim testleri / otomasyon):
        // Console.Clear veya SetCursorPosition cagirmaz, ANSI kacisi basmaz, duz UTF-8 metin olarak 7x53 blogu yazar.
        private static void RenderRedirectedPlain(bool dpiOn, bool adOn, string note)
        {
            GlyphSet g = GetGlyphs(true);
            var sb = new StringBuilder(512);
            sb.AppendLine();
            sb.Append(RedirectedLeftMargin).Append(g.Bar).AppendLine("  ETODPX");
            sb.Append(RedirectedLeftMargin).AppendLine(g.Bar);
            sb.AppendLine(BuildPlainFeatureRow(RedirectedLeftMargin, g, "1", "DPI", dpiOn));
            sb.Append(RedirectedLeftMargin).AppendLine(g.Bar);
            sb.AppendLine(BuildPlainFeatureRow(RedirectedLeftMargin, g, "2", "DNS AdBlocker", adOn));
            sb.Append(RedirectedLeftMargin).AppendLine(g.Bar);
            sb.Append(RedirectedLeftMargin).Append(g.Bar)
              .Append("  1").Append(g.ToggleDesc)
              .Append("2").Append(g.ToggleDesc)
              .Append("B").Append(g.BgDesc)
              .Append("Q").AppendLine(g.QuitDesc);
            if (!string.IsNullOrEmpty(note))
            {
                sb.AppendLine();
                sb.Append(RedirectedLeftMargin).Append("   ").AppendLine(note);
            }
            Console.Out.Write(sb.ToString());
            Console.Out.Flush();
        }

        // Windows 10/11 Virtual Terminal (24-bit TrueColor) CONOUT$ + WriteConsoleW titresimsiz (flicker-free) ortali 7x53 cizim.
        private static void RenderVtMonochrome(bool dpiOn, bool adOn, string note, bool isAlert)
        {
            int winCols, winRows;
            GetWindowDimensions(out winCols, out winRows);

            bool resized = (winCols != _lastWinCols || winRows != _lastWinRows);
            _lastWinCols = winCols;
            _lastWinRows = winRows;

            int topPad, leftPadCols;
            ComputeCenteredMargins(winCols, winRows, out topPad, out leftPadCols);
            string leftPad = leftPadCols > 0 ? new string(' ', leftPadCols) : string.Empty;
            GlyphSet g = GetGlyphs(_unicodeGlyphsSupported);

            var sb = new StringBuilder(1536);
            sb.Append("\x1b[?25l").Append(AnsiBgCanvas);
            if (resized)
            {
                sb.Append("\x1b[2J");
            }
            sb.Append("\x1b[H");

            for (int i = 0; i < topPad; i++)
            {
                sb.Append(AnsiEraseToEol).Append("\r\n");
            }

            // Satir 1: │  ETODPX
            sb.Append(AnsiBgCanvas).Append(leftPad)
              .Append(AnsiFgBar).Append(g.Bar)
              .Append("  ")
              .Append(AnsiFgTitle).Append("ETODPX")
              .Append(AnsiEraseToEol).Append("\r\n");

            // Satir 2: │
            sb.Append(AnsiBgCanvas).Append(leftPad)
              .Append(AnsiFgBar).Append(g.Bar)
              .Append(AnsiEraseToEol).Append("\r\n");

            // Satir 3: │   1   DPI                           AÇIK   ░░░░░░██
            AppendVtFeatureRow(sb, leftPad, g, "1", "DPI", dpiOn);

            // Satir 4: │ (1 ve 2 gri tus rozetlerinin dikeyde birbirine yapismasini onleyen omurga satiri)
            sb.Append(AnsiBgCanvas).Append(leftPad)
              .Append(AnsiFgBar).Append(g.Bar)
              .Append(AnsiEraseToEol).Append("\r\n");

            // Satir 5: │   2   DNS AdBlocker               KAPALI   ██░░░░░░
            AppendVtFeatureRow(sb, leftPad, g, "2", "DNS AdBlocker", adOn);

            // Satir 6: │
            sb.Append(AnsiBgCanvas).Append(leftPad)
              .Append(AnsiFgBar).Append(g.Bar)
              .Append(AnsiEraseToEol).Append("\r\n");

            // Satir 7: │  1 Aç/Kapat    2 Aç/Kapat    B Arka Plan    Q Çıkış
            sb.Append(AnsiBgCanvas).Append(leftPad)
              .Append(AnsiFgBar).Append(g.Bar)
              .Append("  ")
              .Append(AnsiFgHintKey).Append("1").Append(AnsiFgHintDesc).Append(g.ToggleDesc)
              .Append(AnsiFgHintKey).Append("2").Append(AnsiFgHintDesc).Append(g.ToggleDesc)
              .Append(AnsiFgHintKey).Append("B").Append(AnsiFgHintDesc).Append(g.BgDesc)
              .Append(AnsiFgHintKey).Append("Q").Append(AnsiFgHintDesc).Append(g.QuitDesc)
              .Append(AnsiEraseToEol).Append("\r\n");

            if (!string.IsNullOrEmpty(note))
            {
                string clippedNote = note;
                int maxNoteCols = Math.Max(8, winCols - leftPadCols - 4);
                if (clippedNote.Length > maxNoteCols)
                    clippedNote = clippedNote.Substring(0, maxNoteCols);

                sb.Append(AnsiEraseToEol).Append("\r\n");
                sb.Append(AnsiBgCanvas).Append(leftPad).Append("   ")
                  .Append(isAlert ? AnsiFgLabel : AnsiFgHintDesc)
                  .Append(clippedNote)
                  .Append(AnsiEraseToEol).Append("\r\n");
            }

            sb.Append(AnsiBgCanvas).Append("\x1b[J");
            WriteConOut(sb.ToString());
        }

        private static void AppendVtFeatureRow(StringBuilder sb, string leftPad, GlyphSet g, string keyNumber, string label, bool isOn)
        {
            sb.Append(AnsiBgCanvas).Append(leftPad)
              .Append(AnsiFgBar).Append(g.Bar)
              .Append("  ")
              .Append(AnsiBadge).Append(" ").Append(keyNumber).Append(" ")
              .Append(AnsiBgCanvas).Append("  ")
              .Append(AnsiFgLabel).Append(label.PadRight(LabelAndGapWidth));

            if (isOn)
            {
                sb.Append(AnsiFgOnText).Append(g.OnStatus.PadLeft(StatusColumnWidth))
                  .Append(SliderGap)
                  .Append(AnsiFgOnTrack).Append(g.TrackSix)
                  .Append(AnsiFgOnThumb).Append(g.ThumbTwo);
            }
            else
            {
                sb.Append(AnsiFgOffText).Append(g.OffStatus.PadLeft(StatusColumnWidth))
                  .Append(SliderGap)
                  .Append(AnsiFgOffThumb).Append(g.ThumbTwo)
                  .Append(AnsiFgOffTrack).Append(g.TrackSix);
            }

            sb.Append(AnsiEraseToEol).Append("\r\n");
        }

        // VT desteklenmeyen eski konsol ortamlari icin WriteConsoleW + ConsoleColor ortali 7x53 cizim.
        private static void RenderLegacyConsoleColor(bool dpiOn, bool adOn, string note, bool isAlert)
        {
            int winCols, winRows;
            GetWindowDimensions(out winCols, out winRows);

            bool resized = (winCols != _lastWinCols || winRows != _lastWinRows);
            _lastWinCols = winCols;
            _lastWinRows = winRows;

            int topPad, leftPadCols;
            ComputeCenteredMargins(winCols, winRows, out topPad, out leftPadCols);
            string leftPad = leftPadCols > 0 ? new string(' ', leftPadCols) : string.Empty;
            int padWidth = Math.Max(1, winCols - 1);
            GlyphSet g = GetGlyphs(_unicodeGlyphsSupported);

            Console.BackgroundColor = ConsoleColor.Black;
            if (resized)
            {
                try { Console.Clear(); } catch { }
            }

            try
            {
                CONSOLE_SCREEN_BUFFER_INFO csbi;
                if (_hConOut != IntPtr.Zero && _hConOut != INVALID_HANDLE_VALUE &&
                    GetConsoleScreenBufferInfo(_hConOut, out csbi))
                {
                    var origin = new COORD { X = 0, Y = csbi.srWindow.Top };
                    SetConsoleCursorPosition(_hConOut, origin);
                }
                else
                {
                    Console.SetCursorPosition(0, 0);
                }
            }
            catch
            {
                try { Console.Clear(); } catch { }
            }

            string blankLine = new string(' ', padWidth) + "\r\n";
            for (int i = 0; i < topPad; i++)
                WriteConOut(blankLine);

            // Satir 1: │  ETODPX
            WriteConOut(leftPad);
            WriteColoredConOut(g.Bar, ConsoleColor.DarkGray, ConsoleColor.Black);
            WriteConOut("  ");
            WriteColoredConOut("ETODPX", ConsoleColor.White, ConsoleColor.Black);
            WriteLegacyRestOfLine(leftPadCols + 9, padWidth);

            // Satir 2: │
            WriteConOut(leftPad);
            WriteColoredConOut(g.Bar, ConsoleColor.DarkGray, ConsoleColor.Black);
            WriteLegacyRestOfLine(leftPadCols + 1, padWidth);

            // Satir 3: DPI
            RenderLegacyFeatureRow(leftPad, leftPadCols, g, "1", "DPI", dpiOn, padWidth);

            // Satir 4: │
            WriteConOut(leftPad);
            WriteColoredConOut(g.Bar, ConsoleColor.DarkGray, ConsoleColor.Black);
            WriteLegacyRestOfLine(leftPadCols + 1, padWidth);

            // Satir 5: DNS AdBlocker
            RenderLegacyFeatureRow(leftPad, leftPadCols, g, "2", "DNS AdBlocker", adOn, padWidth);

            // Satir 6: │
            WriteConOut(leftPad);
            WriteColoredConOut(g.Bar, ConsoleColor.DarkGray, ConsoleColor.Black);
            WriteLegacyRestOfLine(leftPadCols + 1, padWidth);

            // Satir 7: │  1 Aç/Kapat    2 Aç/Kapat    B Arka Plan    Q Çıkış
            WriteConOut(leftPad);
            WriteColoredConOut(g.Bar, ConsoleColor.DarkGray, ConsoleColor.Black);
            WriteConOut("  ");
            WriteColoredConOut("1", ConsoleColor.White, ConsoleColor.Black);
            WriteColoredConOut(g.ToggleDesc, ConsoleColor.DarkGray, ConsoleColor.Black);
            WriteColoredConOut("2", ConsoleColor.White, ConsoleColor.Black);
            WriteColoredConOut(g.ToggleDesc, ConsoleColor.DarkGray, ConsoleColor.Black);
            WriteColoredConOut("B", ConsoleColor.White, ConsoleColor.Black);
            WriteColoredConOut(g.BgDesc, ConsoleColor.DarkGray, ConsoleColor.Black);
            WriteColoredConOut("Q", ConsoleColor.White, ConsoleColor.Black);
            WriteColoredConOut(g.QuitDesc, ConsoleColor.DarkGray, ConsoleColor.Black);
            WriteLegacyRestOfLine(leftPadCols + BlockCols, padWidth);

            WriteConOut(blankLine);
            if (!string.IsNullOrEmpty(note))
            {
                WriteConOut(leftPad + "   ");
                int maxNoteCols = Math.Max(1, padWidth - leftPadCols - 4);
                string clipped = note.Length > maxNoteCols ? note.Substring(0, maxNoteCols) : note;
                WriteColoredConOut(clipped, isAlert ? ConsoleColor.Gray : ConsoleColor.DarkGray, ConsoleColor.Black);
                WriteLegacyRestOfLine(leftPadCols + 3 + clipped.Length, padWidth);
            }
            else
            {
                WriteConOut(blankLine);
            }
        }

        private static void RenderLegacyFeatureRow(string leftPad, int leftPadCols, GlyphSet g, string keyNumber, string label, bool isOn, int padWidth)
        {
            WriteConOut(leftPad);
            WriteColoredConOut(g.Bar, ConsoleColor.DarkGray, ConsoleColor.Black);
            WriteConOut("  ");
            WriteColoredConOut(" " + keyNumber + " ", ConsoleColor.Black, ConsoleColor.Gray);
            Console.BackgroundColor = ConsoleColor.Black;
            WriteConOut("  ");
            WriteColoredConOut(label.PadRight(LabelAndGapWidth), ConsoleColor.Gray, ConsoleColor.Black);

            if (isOn)
            {
                WriteColoredConOut(g.OnStatus.PadLeft(StatusColumnWidth), ConsoleColor.White, ConsoleColor.Black);
                WriteConOut(SliderGap);
                WriteColoredConOut(g.TrackSix, ConsoleColor.DarkGray, ConsoleColor.Black);
                WriteColoredConOut(g.ThumbTwo, ConsoleColor.White, ConsoleColor.Black);
            }
            else
            {
                WriteColoredConOut(g.OffStatus.PadLeft(StatusColumnWidth), ConsoleColor.DarkGray, ConsoleColor.Black);
                WriteConOut(SliderGap);
                WriteColoredConOut(g.ThumbTwo, ConsoleColor.Gray, ConsoleColor.Black);
                WriteColoredConOut(g.TrackSix, ConsoleColor.DarkGray, ConsoleColor.Black);
            }

            WriteLegacyRestOfLine(leftPadCols + BlockCols, padWidth);
        }

        private static void WriteColoredConOut(string text, ConsoleColor fg, ConsoleColor bg)
        {
            Console.ForegroundColor = fg;
            Console.BackgroundColor = bg;
            WriteConOut(text);
        }

        private static void WriteLegacyRestOfLine(int writtenChars, int padWidth)
        {
            Console.BackgroundColor = ConsoleColor.Black;
            Console.ForegroundColor = ConsoleColor.Gray;
            int rem = padWidth - writtenChars;
            if (rem > 0) WriteConOut(new string(' ', rem) + "\r\n");
            else WriteConOut("\r\n");
        }

        private static string DpiStatus()
        {
            return IsDpiOn() ? "AÇIK" : "KAPALI";
        }

        private static string AdStatus()
        {
            return IsAdOn() ? "AÇIK" : "KAPALI";
        }

        private static void Toggle(int key)
        {
            lock (StateLock)
            {
                try
                {
                    if (key == '1')
                    {
                        if (_isolated)
                        {
                            _simulatedDpi = !_simulatedDpi;
                        }
                        else if (_dpi.IsRunning)
                        {
                            _dpi.Stop();
                        }
                        else
                        {
                            try { _dpi.Start(); }
                            catch { _dpi.Stop(); throw; }
                        }
                    }
                    else if (key == '2')
                    {
                        if (_ads.IsRunning || _ads.Pending)
                        {
                            _ads.Stop();
                        }
                        else
                        {
                            string recoveryMsg;
                            DomainRules rules = _lists.LoadRules(out recoveryMsg);
                            _ads.Start(rules);
                            if (!string.IsNullOrEmpty(recoveryMsg))
                                Notify(recoveryMsg);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Notify("Hata: " + ex.Message);
                }
            }
        }

        private static bool TryStopAll()
        {
            lock (StateLock)
            {
                bool ok = true;
                try
                {
                    if (_ads != null) _ads.Stop();
                }
                catch (Exception ex)
                {
                    ok = false;
                    Notify("DNS geri alınamadı: " + ex.Message);
                }

                try
                {
                    if (!_isolated && _dpi != null && _dpi.IsRunning) _dpi.Stop();
                    _simulatedDpi = false;
                }
                catch { }

                return ok;
            }
        }

        private static void OnPowerBroadcastResume()
        {
            AdBlocker ads = _ads;
            if (ads != null && !_isolated)
            {
                ads.NotifyPowerResume();
            }
        }

        // Kilit yarisina takilmadan zaman sinirli surec ici temizlik (hatalar DnsJournal'a yazilir).
        private static void EmergencyCleanup()
        {
            AdBlocker ads = _ads;
            if (ads != null)
            {
                ads.EmergencyStop(1200);
            }

            try
            {
                DpiEngine dpi = _dpi;
                if (!_isolated && dpi != null && dpi.IsRunning) dpi.Stop();
            }
            catch { }
        }

        private static bool OnConsoleCtrl(int ctrlType)
        {
            EmergencyCleanup();
            return false;
        }

        private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            EmergencyCleanup();
        }

        private static void Notify(string message)
        {
            _notice = message;
            NotifyIcon icon = _tray;
            if (icon != null)
            {
                try { icon.ShowBalloonTip(4000, "ETODPX", message, ToolTipIcon.Warning); }
                catch { }
            }
            else if (Console.IsInputRedirected)
            {
                Console.Error.WriteLine(message);
            }
        }

        private static void HideConsoleForTray()
        {
            _hiddenConsoleHwnd = IntPtr.Zero;
            _consoleDetached = false;

            try
            {
                IntPtr hwnd = GetConsoleWindow();
                uint[] pids = new uint[4];
                uint count = GetConsoleProcessList(pids, 4u);
                if (hwnd != IntPtr.Zero && count <= 1u)
                {
                    ShowWindow(hwnd, SW_HIDE);
                    _hiddenConsoleHwnd = hwnd;
                    return;
                }
            }
            catch { }

            try
            {
                if (FreeConsole())
                    _consoleDetached = true;
            }
            catch { }
        }

        private static void RestoreConsoleFromTray()
        {
            if (_hiddenConsoleHwnd != IntPtr.Zero)
            {
                try
                {
                    ShowWindow(_hiddenConsoleHwnd, SW_SHOW);
                    SetForegroundWindow(_hiddenConsoleHwnd);
                }
                catch { }
                _hiddenConsoleHwnd = IntPtr.Zero;
                return;
            }

            if (_consoleDetached)
            {
                try
                {
                    if (AllocConsole())
                    {
                        try { SetConsoleCtrlHandler(CtrlHandler, true); } catch { }
                        Console.OutputEncoding = new UTF8Encoding(false);
                        var stdOut = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
                        var stdErr = new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true };
                        var stdIn = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
                        Console.SetOut(stdOut);
                        Console.SetError(stdErr);
                        Console.SetIn(stdIn);
                    }
                }
                catch { }
                _consoleDetached = false;
            }
        }

        // Sistem tepsisi menusu yalnizca: DPI, AdBlocker, Konsolu Goster ve Cikis ogelerini icerir.
        // Kapanis / uyku mesajlari zaten surekli yasayan LifecycleMessagePump STA is parcaciginda dinlenir.
        private static bool RunBackgroundTray()
        {
            bool showConsoleRequested = false;

            using (var menu = new ContextMenuStrip())
            using (var icon = new NotifyIcon())
            {
                ToolStripItem motor = menu.Items.Add("DPI", null, delegate { Toggle('1'); });
                ToolStripItem blocker = menu.Items.Add("DNS AdBlocker", null, delegate { Toggle('2'); });
                menu.Items.Add("Konsolu Göster", null, delegate
                {
                    showConsoleRequested = true;
                    Application.ExitThread();
                });
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add("Çıkış", null, delegate
                {
                    if (TryStopAll())
                    {
                        showConsoleRequested = false;
                        Application.ExitThread();
                    }
                });

                menu.Opening += delegate
                {
                    motor.Text = "DPI : " + DpiStatus();
                    blocker.Text = "DNS AdBlocker : " + AdStatus();
                };

                icon.DoubleClick += delegate
                {
                    showConsoleRequested = true;
                    Application.ExitThread();
                };

                icon.Text = _isolated ? "ETODPX (İzole)" : "ETODPX";
                icon.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
                icon.ContextMenuStrip = menu;
                icon.Visible = true;
                _tray = icon;

                HideConsoleForTray();
                try
                {
                    Application.Run();
                }
                finally
                {
                    _tray = null;
                    icon.Visible = false;
                }
            }

            return showConsoleRequested;
        }
    }
}
