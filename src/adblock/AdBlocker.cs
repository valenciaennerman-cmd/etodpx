using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;

namespace Etodpx.AdBlock
{
    internal enum DnsPolicyHealth
    {
        Healthy = 0,
        Missing = 1,
        Tampered = 2,
        Overridden = 3
    }

    internal interface IDnsPolicy
    {
        void Apply(DomainRules rules);
        void Restore();
    }

    internal interface IDnsReliabilityPolicy : IDnsPolicy
    {
        void ApplyCatchAll(string[] failoverServers, DomainRules rulesForLegacyFallback);
        DnsPolicyHealth CheckHealth();
    }

    // YALNIZCA Faz 0 geriye donuk birim testi (TestDns.cs + FakePolicy.ps1) uyumlulugu icin korunur.
    // Uretim yolu (Terminal.cs ve AdBlocker) bunu KULLANMAZ; surec ici Win32 NativeNrptPolicy kullanir.
    internal sealed class WindowsPolicy : IDnsReliabilityPolicy
    {
        public void Apply(DomainRules rules)
        {
            if (rules == null) throw new ArgumentNullException("rules");
            ApplyCatchAll(null, rules);
        }

        public void ApplyCatchAll(string[] failoverServers, DomainRules rulesForLegacyFallback)
        {
            var servers = new List<string> { "127.0.0.1" };
            string legacyBlocked = string.Empty;
            string legacyAllowed = string.Empty;
            if (rulesForLegacyFallback != null &&
                rulesForLegacyFallback.BlockCount + rulesForLegacyFallback.AllowCount <= 256)
            {
                legacyBlocked = rulesForLegacyFallback.Namespaces(false);
                legacyAllowed = rulesForLegacyFallback.Namespaces(true);
            }

            string request = "apply\n" +
                             string.Join(",", servers.ToArray()) + "\n" +
                             legacyBlocked + "\n" +
                             legacyAllowed + "\n";
            RunLegacyTestScript(request);
        }

        public void Restore()
        {
            RunLegacyTestScript("restore\n");
        }

        public DnsPolicyHealth CheckHealth()
        {
            return DnsPolicyHealth.Healthy;
        }

        private static void RunLegacyTestScript(string stdinPayload)
        {
            string script;
            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Policy.ps1"))
            {
                if (stream == null) throw new InvalidOperationException("Gömülü test ilke betiği bulunamadı.");
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                    script = reader.ReadToEnd();
            }

            script += @"
$ErrorActionPreference = 'Stop'
try {
    Import-Module (Join-Path $PSHOME 'Modules\DnsClient\DnsClient.psd1')
    $op = [Console]::ReadLine()
    switch ($op) {
        'apply' {
            $serversCsv = [Console]::ReadLine()
            $legacyBlocked = [Console]::ReadLine()
            $legacyAllowed = [Console]::ReadLine()
            if (Get-Command Enable-AdBlockCatchAll -ErrorAction SilentlyContinue) {
                Enable-AdBlockCatchAll $serversCsv
            } else {
                Add-AdBlockPolicy $legacyBlocked $legacyAllowed
            }
            [Console]::WriteLine('OK')
        }
        'restore' {
            Restore-AdBlock
            [Console]::WriteLine('OK')
        }
        default { throw 'DNS işlem türü geçersiz.' }
    }
} catch {
    [Console]::WriteLine('ERR:' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($_.Exception.Message)))
    exit 1
}";

            var info = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                Arguments = "-NoLogo -NoProfile -NonInteractive -EncodedCommand " +
                            Convert.ToBase64String(Encoding.Unicode.GetBytes(script)),
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using (Process process = Process.Start(info))
            {
                var output = process.StandardOutput.ReadToEndAsync();
                process.BeginErrorReadLine();
                var sent = process.StandardInput.WriteAsync(stdinPayload);
                if (!process.WaitForExit(45000))
                {
                    try { process.Kill(); } catch { }
                    process.WaitForExit();
                    throw new TimeoutException("DNS işlemi zaman aşımına uğradı.");
                }

                string reply = (output.Result ?? string.Empty).Trim();
                if (process.ExitCode == 0 && reply == "OK")
                {
                    sent.Wait();
                    return;
                }

                string error = "Windows DNS ilkesi doğrulanamadı.";
                if (reply.StartsWith("ERR:", StringComparison.Ordinal))
                    reply = reply.Substring(4);
                if (reply.Length != 0)
                {
                    try { error = Encoding.UTF8.GetString(Convert.FromBase64String(reply)); }
                    catch (FormatException) { }
                }
                throw new InvalidOperationException(error);
            }
        }
    }

    internal sealed class AdBlocker : IDisposable
    {
        private const int GuardianReadyTimeoutMs = 2000;

        private readonly object _gate = new object();
        private readonly IDnsPolicy _policy;
        private readonly IDnsUpstream _upstream;
        private readonly DnsJournal _journal;
        private readonly string _journalDirectory;
        private readonly int _port;
        private readonly bool _enableSystemEvents;
        private readonly string _guardianExePath;

        private DnsSink _sinkV4;
        private DnsSink _sinkV6;
        private DnsJournalEntry _activeJournal;
        private Timer _networkDebounceTimer;
        private GuardianProcessSession _guardianSession;
        private bool _eventsHooked;
        private volatile bool _pending;
        private volatile bool _active;

        internal event Action<string> Fault;

        internal AdBlocker(IDnsPolicy policy, int port)
            : this(policy, port, policy is INrptPolicyBackend ? new SystemDnsUpstream() : null, null, false, null)
        {
        }

        internal AdBlocker(IDnsPolicy policy, int port, IDnsUpstream upstream, string journalDirectory, bool enableSystemEvents)
            : this(policy, port, upstream, journalDirectory, enableSystemEvents, null)
        {
        }

        internal AdBlocker(IDnsPolicy policy, int port, IDnsUpstream upstream, string journalDirectory,
                           bool enableSystemEvents, string guardianExePath)
        {
            if (policy == null) throw new ArgumentNullException("policy");
            _policy = policy;
            _port = port;
            _upstream = upstream;
            _journalDirectory = journalDirectory;
            _journal = string.IsNullOrEmpty(journalDirectory) ? null : new DnsJournal(journalDirectory);
            _enableSystemEvents = enableSystemEvents;
            _guardianExePath = guardianExePath;
        }

        internal bool IsRunning
        {
            get
            {
                lock (_gate)
                {
                    return _active && _sinkV4 != null && !_sinkV4.FailedState &&
                           (_sinkV6 == null || !_sinkV6.FailedState);
                }
            }
        }

        internal bool Pending { get { lock (_gate) return _pending; } }
        internal int Port { get { lock (_gate) return _sinkV4 == null ? 0 : _sinkV4.Port; } }
        internal bool HasIpv6Listener { get { lock (_gate) return _sinkV6 != null && !_sinkV6.FailedState; } }

        internal int GuardianProcessId
        {
            get { lock (_gate) return _guardianSession == null ? 0 : _guardianSession.ProcessId; }
        }

        internal bool IsGuardianAlive
        {
            get { lock (_gate) return _guardianSession != null && _guardianSession.IsAlive; }
        }

        internal IntPtr Ipv4UdpSocketHandle
        {
            get { lock (_gate) return _sinkV4 == null ? IntPtr.Zero : _sinkV4.UdpSocketHandle; }
        }

        internal IntPtr Ipv4TcpSocketHandle
        {
            get { lock (_gate) return _sinkV4 == null ? IntPtr.Zero : _sinkV4.TcpSocketHandle; }
        }

        // Acilista veya --geri-al kipiyle hem volatile hem eski kalici EtoDPX kurallarini surec ici temizler.
        internal static bool RecoverIfNeeded(IDnsPolicy policy, string journalDirectory, bool forceRestore, out string message)
        {
            if (policy == null) throw new ArgumentNullException("policy");
            message = null;

            DnsJournal journal = string.IsNullOrEmpty(journalDirectory) ? null : new DnsJournal(journalDirectory);
            DnsJournalEntry entry = null;
            bool hadDirtyJournal = journal != null && journal.NeedsRecovery(out entry);

            if (!forceRestore && !hadDirtyJournal)
            {
                policy.Restore();
                return false;
            }

            try
            {
                bool alreadyRecoveredByGuardian = entry != null && entry.State == DnsJournalState.RecoveredByGuardian;
                if (journal != null && hadDirtyJournal && !alreadyRecoveredByGuardian)
                    journal.BeginRestore(entry);

                policy.Restore();

                if (journal != null)
                    journal.Clear();

                if (hadDirtyJournal)
                {
                    message = alreadyRecoveredByGuardian
                        ? "Önceki oturum çökme bekçisi tarafından güvenle geri alındı."
                        : "Önceki oturumdan kalan DNS ayarı güvenle geri alındı.";
                }
                return hadDirtyJournal;
            }
            catch (Exception ex)
            {
                string errText = "DNS kurtarma hatası: " + ex.Message;
                if (journal != null)
                {
                    try { journal.MarkFault(entry, errText); } catch { }
                }
                throw new InvalidOperationException(errText, ex);
            }
        }

        // Kesin Start sirasi:
        // 1) DnsSink dinleyicilerini bagla (HANDLE_FLAG_INHERIT = 0)
        // 2) --koruyucu bekcisini CreateProcessW(bInheritHandles = false) ile baslat ve Ready olayini bekle (maks 2000 ms)
        // 3) NRPT kuralini yaz.
        internal void Start(DomainRules rules)
        {
            if (rules == null) throw new ArgumentNullException("rules");

            lock (_gate)
            {
                if (_sinkV4 != null) return;
                if (_pending) StopLocked();

                if (_upstream != null) _upstream.Refresh();

                // 1. Dinleyicileri NRPT'ye dokunmadan once ac.
                var v4 = new DnsSink(rules, IPAddress.Loopback, _port, _upstream);
                DnsSink v6 = null;
                try
                {
                    if (Socket.OSSupportsIPv6)
                    {
                        try
                        {
                            v6 = new DnsSink(rules, IPAddress.IPv6Loopback, v4.Port, _upstream);
                        }
                        catch (SocketException)
                        {
                            if (_port == 53) throw;
                            v6 = null;
                        }
                    }
                }
                catch
                {
                    v4.Dispose();
                    throw;
                }

                _sinkV4 = v4;
                _sinkV6 = v6;

                // 2. NRPT yazilmadan ONCE bekciyi baslat ve OpenProcess sonrasi Ready el sikismasini dogrula.
                // Bekci hazir olmazsa NRPT'ye hic dokunmadan DnsSink kapatilir ve acik hata firlatilir.
                try
                {
                    StartGuardianAndAwaitReadyLocked();
                }
                catch
                {
                    StopGuardianLocked();
                    CloseSinks();
                    throw;
                }

                v4.Failed += delegate { ThreadPool.QueueUserWorkItem(delegate { OnSinkFailure(v4); }); };
                if (v6 != null)
                    v6.Failed += delegate { ThreadPool.QueueUserWorkItem(delegate { OnSinkFailure(v6); }); };

                // 3. Islem kaydini ve gecici NRPT kuralini yaz.
                try
                {
                    string[] originalUpstream = _upstream == null ? new string[0] : _upstream.GetFailoverServers();
                    string[] assigned = new[] { NativeNrptPolicy.LoopbackDnsOnly };

                    if (_journal != null)
                        _activeJournal = _journal.BeginApply(assigned, originalUpstream);

                    _pending = true;

                    var relPolicy = _policy as IDnsReliabilityPolicy;
                    if (relPolicy != null)
                        relPolicy.ApplyCatchAll(null, rules);
                    else
                        _policy.Apply(rules);

                    if (v4.FailedState || (v6 != null && v6.FailedState))
                        throw new IOException("DNS dinleyicisi başlatılamadı.");

                    if (_journal != null)
                        _journal.MarkActive(_activeJournal, assigned);

                    _active = true;
                    HookSystemEvents();
                }
                catch
                {
                    StopLocked();
                    throw;
                }
            }
        }

        private void StartGuardianAndAwaitReadyLocked()
        {
            if (string.IsNullOrEmpty(_guardianExePath))
                return;

            StopGuardianLocked();

            int myPid = Process.GetCurrentProcess().Id;
            var nativeNrpt = _policy as NativeNrptPolicy;
            string testHkcu = nativeNrpt != null ? nativeNrpt.TestHkcuBaseSubKey : null;

            _guardianSession = GuardianProcessSession.StartAndWaitReady(
                _guardianExePath,
                myPid,
                testHkcu,
                _journalDirectory,
                GuardianReadyTimeoutMs);
        }

        private void StopGuardianLocked()
        {
            if (_guardianSession != null)
            {
                try { _guardianSession.Dispose(); }
                catch { }
                _guardianSession = null;
            }
        }

        // Liste guncellemesinde calisan engelleyiciyi kesintiye ugratmadan kurallari canli degistirir.
        internal void ReloadRules(DomainRules newRules)
        {
            if (newRules == null) throw new ArgumentNullException("newRules");
            lock (_gate)
            {
                if (_sinkV4 != null) _sinkV4.UpdateRules(newRules);
                if (_sinkV6 != null) _sinkV6.UpdateRules(newRules);
            }
        }

        // Arka plan STA mesaj penceresinden gelen WM_POWERBROADCAST (uyku/hazirda beklet/Fast Startup donusu) kancasi.
        internal void NotifyPowerResume()
        {
            ScheduleEnvironmentCheck();
        }

        // Uyku donusu veya ag adaptoru degisiminde ust sunuculari ve ilke sagligini surec ici Win32 ile denetler.
        internal void HandleEnvironmentChange()
        {
            string faultMsg = null;
            lock (_gate)
            {
                if (!_active || _sinkV4 == null) return;

                if (_upstream != null)
                    _upstream.Refresh();

                if (_sinkV4.FailedState || (_sinkV6 != null && _sinkV6.FailedState))
                {
                    faultMsg = "DNS dinleyicisi ağ geçişinde durdu.";
                }
                else
                {
                    var relPolicy = _policy as IDnsReliabilityPolicy;
                    if (relPolicy != null)
                    {
                        try
                        {
                            DnsPolicyHealth health = relPolicy.CheckHealth();
                            if (health == DnsPolicyHealth.Tampered)
                            {
                                _active = false;
                                _pending = false;
                                UnhookSystemEvents();
                                StopGuardianLocked();
                                CloseSinks();
                                if (_journal != null)
                                {
                                    try { _journal.Clear(); } catch { }
                                }
                                faultMsg = "DNS kuralı dışarıdan değiştirildi; mevcut ayar korundu ve AdBlocker durduruldu.";
                            }
                            else if (health == DnsPolicyHealth.Overridden)
                            {
                                faultMsg = "Başka bir yazılım DNS ilkesini devraldı; AdBlocker güvenle durduruldu.";
                            }
                            else if (health == DnsPolicyHealth.Missing)
                            {
                                faultMsg = "DNS ilkesi sistemden kaldırıldı; AdBlocker durduruldu.";
                            }
                        }
                        catch
                        {
                        }
                    }
                }

                if (faultMsg != null && _pending)
                {
                    try { StopLocked(); }
                    catch (Exception ex) { faultMsg += " " + ex.Message; }
                }
            }

            if (faultMsg != null)
            {
                Action<string> notify = Fault;
                if (notify != null) notify(faultMsg);
            }
        }

        private void HookSystemEvents()
        {
            if (!_enableSystemEvents || _eventsHooked) return;
            try
            {
                NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
                _eventsHooked = true;
            }
            catch { }
        }

        private void UnhookSystemEvents()
        {
            if (!_eventsHooked) return;
            _eventsHooked = false;
            try { NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged; } catch { }
            if (_networkDebounceTimer != null)
            {
                try { _networkDebounceTimer.Dispose(); } catch { }
                _networkDebounceTimer = null;
            }
        }

        private void OnNetworkAddressChanged(object sender, EventArgs e)
        {
            ScheduleEnvironmentCheck();
        }

        private void ScheduleEnvironmentCheck()
        {
            lock (_gate)
            {
                if (!_active) return;
                if (_networkDebounceTimer == null)
                {
                    _networkDebounceTimer = new Timer(delegate { HandleEnvironmentChange(); }, null, 500, Timeout.Infinite);
                }
                else
                {
                    try { _networkDebounceTimer.Change(500, Timeout.Infinite); } catch { }
                }
            }
        }

        private void OnSinkFailure(DnsSink failed)
        {
            string error = "DNS dinleyicisi beklenmedik şekilde durdu.";
            lock (_gate)
            {
                if (failed != _sinkV4 && failed != _sinkV6) return;
                try { StopLocked(); }
                catch (Exception ex) { error += " " + ex.Message; }
            }
            Action<string> notify = Fault;
            if (notify != null) notify(error);
        }

        internal void Stop()
        {
            lock (_gate)
            {
                StopLocked();
            }
        }

        // Kapanis / oturum kapatma (WM_ENDSESSION / SetConsoleCtrlHandler) sirasinda kilit yarisina
        // takilmadan zaman sinirli surec ici temizlik yapar.
        // Kilitsiz dalda bekci veya soket alanlarina yarisli erisim YAPILMAZ; dogrudan is parcacigi guvenli
        // NativeNrpt geri almasi calistirilir ve hata varsa DnsJournal'a yazilir.
        internal void EmergencyStop(int lockTimeoutMs)
        {
            bool lockTaken = false;
            try
            {
                Monitor.TryEnter(_gate, lockTimeoutMs > 0 ? lockTimeoutMs : 1200, ref lockTaken);
                if (lockTaken)
                {
                    StopLocked();
                    return;
                }

                if (_pending)
                {
                    try
                    {
                        _policy.Restore();
                        _pending = false;
                        _active = false;
                        if (_journal != null)
                        {
                            try { _journal.Clear(); } catch { }
                        }
                    }
                    catch (Exception ex)
                    {
                        if (_journal != null)
                        {
                            try { _journal.MarkFault(null, "Acil kapanış temizlik hatası: " + ex.Message); }
                            catch { }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (_journal != null)
                {
                    try { _journal.MarkFault(null, "Acil kapanış temizlik hatası: " + ex.Message); }
                    catch { }
                }
            }
            finally
            {
                if (lockTaken) Monitor.Exit(_gate);
            }
        }

        // Kesin Stop sirasi:
        // 1) ONCE _policy.Restore() cagirilir.
        // 2) _policy.Restore() basarisiz olursa bekci ve dinleyici CANLI birakilir ki surec kapanirsa bekci temizligi devralsin.
        // 3) YALNIZCA _policy.Restore() basariyla tamamlandiktan sonra bekci (StopGuardianLocked) ve dinleyiciler (CloseSinks) durdurulur.
        private void StopLocked()
        {
            UnhookSystemEvents();

            if (_pending)
            {
                _active = false;
                if (_journal != null)
                {
                    try { _journal.BeginRestore(_activeJournal); } catch { }
                }

                try
                {
                    _policy.Restore();
                }
                catch (Exception ex)
                {
                    if (_journal != null)
                    {
                        try { _journal.MarkFault(_activeJournal, ex.Message); } catch { }
                    }
                    throw;
                }

                _pending = false;
                _activeJournal = null;
                if (_journal != null)
                {
                    try { _journal.Clear(); } catch { }
                }
            }

            StopGuardianLocked();
            CloseSinks();
        }

        private void CloseSinks()
        {
            if (_sinkV4 != null)
            {
                try { _sinkV4.Dispose(); } catch { }
                _sinkV4 = null;
            }
            if (_sinkV6 != null)
            {
                try { _sinkV6.Dispose(); } catch { }
                _sinkV6 = null;
            }
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
