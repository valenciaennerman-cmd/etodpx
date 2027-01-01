using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace Etodpx.AdBlock
{
    internal interface INrptPolicyBackend : IDnsReliabilityPolicy
    {
        bool IsVolatile { get; }
    }

    // Soket ve isletim sistemi taniticilarinin alt sureclere (--koruyucu vb.) miras kalmasini onler.
    internal static class Win32HandleIsolation
    {
        internal const uint HANDLE_FLAG_INHERIT = 0x00000001u;

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        internal static extern bool SetHandleInformation(IntPtr hObject, uint dwMask, uint dwFlags);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        internal static extern bool GetHandleInformation(IntPtr hObject, out uint lpdwFlags);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        internal static extern bool SetProcessShutdownParameters(uint dwLevel, uint dwFlags);

        internal static void DisableInheritance(Socket socket)
        {
            if (socket == null) return;
            try
            {
                IntPtr h = socket.Handle;
                if (h != IntPtr.Zero && h != new IntPtr(-1))
                {
                    SetHandleInformation(h, HANDLE_FLAG_INHERIT, 0u);
                }
            }
            catch { }
        }

        internal static bool IsInheritable(IntPtr handle)
        {
            if (handle == IntPtr.Zero || handle == new IntPtr(-1)) return false;
            uint flags;
            if (!GetHandleInformation(handle, out flags)) return false;
            return (flags & HANDLE_FLAG_INHERIT) != 0u;
        }
    }

    // Surec ici Win32 (advapi32.dll + dnsapi.dll) tabanli gecici (REG_OPTION_VOLATILE) NRPT yonetimi.
    // Uretim yolunda powershell.exe alt sureci baslatmaz.
    // Elektrik kesintisi, BSOD veya yeniden baslatmada volatile anahtar bellekle birlikte silinir.
    internal sealed class NativeNrptPolicy : INrptPolicyBackend
    {
        internal static readonly IntPtr HkeyLocalMachine = new IntPtr(unchecked((int)0x80000002));
        internal static readonly IntPtr HkeyCurrentUser = new IntPtr(unchecked((int)0x80000001));

        internal const string ProductionPolicySubKey =
            @"SYSTEM\CurrentControlSet\Services\Dnscache\Parameters\DnsPolicyConfig";
        internal const string ProductionGpoSubKey =
            @"SOFTWARE\Policies\Microsoft\Windows NT\DNSClient\DnsPolicyConfig";

        internal const string OwnerPrefix = "etodpx-20c4feba-1e87-46d0-9474-970520ee7689/";
        internal const string RuleTitleV1 = "EtoDPX AdBlocker v1";
        internal const string RuleTitleV2 = "EtoDPX AdBlocker v2";
        internal const string OwnedSubKeyName = "{20C4FEBA-1E87-46D0-9474-970520EE7689}";
        internal const string LoopbackDnsOnly = "127.0.0.1";

        internal const uint REG_OPTION_NON_VOLATILE = 0x00000000u;
        internal const uint REG_OPTION_VOLATILE = 0x00000001u;
        internal const uint REG_CREATED_NEW_KEY = 0x00000001u;
        internal const uint REG_OPENED_EXISTING_KEY = 0x00000002u;

        private const int KEY_QUERY_VALUE = 0x0001;
        private const int KEY_SET_VALUE = 0x0002;
        private const int KEY_CREATE_SUB_KEY = 0x0004;
        private const int KEY_ENUMERATE_SUB_KEYS = 0x0008;
        private const int DELETE = 0x00010000;
        private const int KEY_WOW64_64KEY = 0x0100;
        private const int KEY_READ = 0x20019 | KEY_WOW64_64KEY;
        private const int KEY_WRITE = 0x20006 | KEY_WOW64_64KEY;
        private const int KEY_READ_WRITE = KEY_READ | KEY_WRITE | DELETE;

        private const uint REG_SZ = 1u;
        private const uint REG_DWORD = 4u;
        private const uint REG_MULTI_SZ = 7u;

        private const int ERROR_SUCCESS = 0;
        private const int ERROR_FILE_NOT_FOUND = 2;
        private const int ERROR_NO_MORE_ITEMS = 259;
        private const int ERROR_MORE_DATA = 234;
        internal const int ERROR_CHILD_MUST_BE_VOLATILE = 1021;

        private const uint ConfigOptionsGenericDns = 0x00000008u;

        private const uint SC_MANAGER_CONNECT = 0x0001u;
        private const uint SERVICE_PAUSE_CONTINUE = 0x0040u;
        private const uint SERVICE_CONTROL_PARAMCHANGE = 0x00000006u;

        [StructLayout(LayoutKind.Sequential)]
        private struct SERVICE_STATUS
        {
            public uint dwServiceType;
            public uint dwCurrentState;
            public uint dwControlsAccepted;
            public uint dwWin32ExitCode;
            public uint dwServiceSpecificExitCode;
            public uint dwCheckPoint;
            public uint dwWaitHint;
        }

        [DllImport("advapi32.dll", EntryPoint = "RegCreateKeyExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int RegCreateKeyExW(
            IntPtr hKey,
            string lpSubKey,
            uint reserved,
            string lpClass,
            uint dwOptions,
            int samDesired,
            IntPtr lpSecurityAttributes,
            out IntPtr phkResult,
            out uint lpdwDisposition);

        [DllImport("advapi32.dll", EntryPoint = "RegOpenKeyExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int RegOpenKeyExW(
            IntPtr hKey,
            string lpSubKey,
            uint ulOptions,
            int samDesired,
            out IntPtr phkResult);

        [DllImport("advapi32.dll", EntryPoint = "RegSetValueExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int RegSetValueExW(
            IntPtr hKey,
            string lpValueName,
            uint reserved,
            uint dwType,
            byte[] lpData,
            uint cbData);

        [DllImport("advapi32.dll", EntryPoint = "RegQueryValueExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int RegQueryValueExW(
            IntPtr hKey,
            string lpValueName,
            IntPtr lpReserved,
            out uint lpType,
            byte[] lpData,
            ref uint lpcbData);

        [DllImport("advapi32.dll", EntryPoint = "RegEnumKeyExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int RegEnumKeyExW(
            IntPtr hKey,
            uint dwIndex,
            StringBuilder lpName,
            ref uint lpcchName,
            IntPtr lpReserved,
            IntPtr lpClass,
            IntPtr lpcchClass,
            out long lpftLastWriteTime);

        [DllImport("advapi32.dll", EntryPoint = "RegDeleteTreeW", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int RegDeleteTreeW(IntPtr hKey, string lpSubKey);

        [DllImport("advapi32.dll", EntryPoint = "RegDeleteKeyExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int RegDeleteKeyExW(IntPtr hKey, string lpSubKey, int samDesired, uint reserved);

        [DllImport("advapi32.dll", EntryPoint = "RegCloseKey", ExactSpelling = true)]
        private static extern int RegCloseKey(IntPtr hKey);

        [DllImport("advapi32.dll", EntryPoint = "OpenSCManagerW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr OpenSCManagerW(string lpMachineName, string lpDatabaseName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", EntryPoint = "OpenServiceW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", EntryPoint = "ControlService", ExactSpelling = true, SetLastError = true)]
        private static extern bool ControlService(IntPtr hService, uint dwControl, out SERVICE_STATUS lpServiceStatus);

        [DllImport("advapi32.dll", EntryPoint = "CloseServiceHandle", ExactSpelling = true)]
        private static extern bool CloseServiceHandle(IntPtr hSCObject);

        [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache", ExactSpelling = true)]
        private static extern uint DnsFlushResolverCache();

        [DllImport("dnsapi.dll", EntryPoint = "DnsGetPolicyTableInfo", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int DnsGetPolicyTableInfo(
            string pwszName,
            uint dwFlags,
            out IntPtr ppPolicy,
            out uint pdwFlags);

        [DllImport("dnsapi.dll", EntryPoint = "DnsFreePolicyConfig", ExactSpelling = true)]
        private static extern void DnsFreePolicyConfig(IntPtr pPolicy);

        private const int ERROR_OBJECT_NOT_FOUND = 4312; // 0x10D8
        private const int DnsPolicyOffsetGenericServersX64 = 0x48;
        private const int DnsPolicyOffsetConfigOptionsX64 = 0x6C;
        private const int DnsPolicyOffsetNextX64 = 0x70;
        private const string EffectiveProbeDomain = "etodpx-nrpt-probe.invalid";

        private readonly IntPtr _hiveRoot;
        private readonly string _policyConfigSubKey;
        private readonly string _gpoPolicySubKey;
        private readonly string _testHkcuBaseSubKey;
        private readonly bool _useVolatile;
        private readonly Action _flushAndNotify;
        private readonly List<string> _lastWriteSequence = new List<string>(8);
        private uint _lastRuleDisposition;

        internal NativeNrptPolicy()
            : this(HkeyLocalMachine, ProductionPolicySubKey, ProductionGpoSubKey, null, true, FlushAndNotifySystemDns)
        {
        }

        internal NativeNrptPolicy(IntPtr hiveRoot, string policyConfigSubKey, string gpoPolicySubKey,
                                  bool useVolatile, Action flushCache)
            : this(hiveRoot, policyConfigSubKey, gpoPolicySubKey, null, useVolatile, flushCache)
        {
        }

        private NativeNrptPolicy(IntPtr hiveRoot, string policyConfigSubKey, string gpoPolicySubKey,
                                 string testHkcuBaseSubKey, bool useVolatile, Action flushAndNotify)
        {
            if (string.IsNullOrEmpty(policyConfigSubKey))
                throw new ArgumentNullException("policyConfigSubKey");

            _hiveRoot = hiveRoot;
            _policyConfigSubKey = policyConfigSubKey;
            _gpoPolicySubKey = gpoPolicySubKey;
            _testHkcuBaseSubKey = testHkcuBaseSubKey;
            _useVolatile = useVolatile;
            _flushAndNotify = flushAndNotify ?? FlushAndNotifySystemDns;
        }

        // Canli HKLM NRPT'ye hic dokunmadan izole HKCU alt anahtari uzerinde tam Win32 testi icin.
        internal static NativeNrptPolicy CreateForTesting(string hkcuBaseSubKey, bool useVolatile, Action flushCallback)
        {
            if (string.IsNullOrEmpty(hkcuBaseSubKey) ||
                !hkcuBaseSubKey.StartsWith(@"Software\", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("Test kayıt yolu yalnızca HKCU\\Software\\ altında olmalıdır.");
            }
            return new NativeNrptPolicy(
                HkeyCurrentUser,
                hkcuBaseSubKey + @"\DnsPolicyConfig",
                hkcuBaseSubKey + @"\GpoDnsPolicyConfig",
                hkcuBaseSubKey,
                useVolatile,
                flushCallback ?? delegate { });
        }

        public bool IsVolatile { get { return _useVolatile; } }
        internal string TestHkcuBaseSubKey { get { return _testHkcuBaseSubKey; } }
        internal uint LastRuleDisposition { get { return _lastRuleDisposition; } }

        private bool IsProductionHklmTarget
        {
            get
            {
                return _hiveRoot == HkeyLocalMachine &&
                       string.Equals(_policyConfigSubKey, ProductionPolicySubKey, StringComparison.OrdinalIgnoreCase);
            }
        }

        // Dnscache'in canli bellek ici NRPT tablosunu (DAT_18012ccc8) RPC uzerinden salt okunur sorgular.
        // RegNotifyChangeKeyValue eszamansiz tetiklendigi icin yazma/silme sonrasi Dnscache'in tabloyu
        // gercekten guncelledigini dogrulamakta kullanilir.
        internal static bool TryQueryEffectiveLoopbackCatchAll(out bool isLoopbackCatchAllActive)
        {
            isLoopbackCatchAllActive = false;
            if (IntPtr.Size != 8) return false;

            IntPtr pHead = IntPtr.Zero;
            uint flags = 0u;
            try
            {
                int rc = DnsGetPolicyTableInfo(EffectiveProbeDomain, 1u, out pHead, out flags);
                if (rc == ERROR_OBJECT_NOT_FOUND)
                {
                    isLoopbackCatchAllActive = false;
                    return true;
                }
                if (rc != ERROR_SUCCESS)
                {
                    return false;
                }

                IntPtr cur = pHead;
                int guard = 0;
                while (cur != IntPtr.Zero && guard++ < 256)
                {
                    int cfg = Marshal.ReadInt32(cur, DnsPolicyOffsetConfigOptionsX64);
                    if (((uint)cfg & ConfigOptionsGenericDns) != 0u)
                    {
                        IntPtr srvPtr = Marshal.ReadIntPtr(cur, DnsPolicyOffsetGenericServersX64);
                        if (srvPtr != IntPtr.Zero)
                        {
                            string servers = Marshal.PtrToStringUni(srvPtr);
                            if (!string.IsNullOrEmpty(servers) &&
                                servers.IndexOf(LoopbackDnsOnly, StringComparison.Ordinal) >= 0)
                            {
                                isLoopbackCatchAllActive = true;
                                return true;
                            }
                        }
                    }
                    cur = Marshal.ReadIntPtr(cur, DnsPolicyOffsetNextX64);
                }

                isLoopbackCatchAllActive = false;
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (pHead != IntPtr.Zero)
                {
                    try { DnsFreePolicyConfig(pHead); } catch { }
                }
            }
        }

        // Dnscache'in RegNotifyChangeKeyValue olayini isleyip etkin RPC tablosunu guncellemesini
        // sinirli sure bekler ve tablo guncellendikten hemen sonra onbellegi tekrar temizler.
        internal static bool WaitForEffectiveLoopbackCatchAll(bool expectedActive, int timeoutMs)
        {
            if (IntPtr.Size != 8 || timeoutMs <= 0) return false;

            int waited = 0;
            const int stepMs = 10;
            while (true)
            {
                bool active;
                if (!TryQueryEffectiveLoopbackCatchAll(out active))
                    return false;

                if (active == expectedActive)
                {
                    try { DnsFlushResolverCache(); } catch { }
                    return true;
                }

                if (waited >= timeoutMs)
                    return false;

                Thread.Sleep(stepMs);
                waited += stepMs;
            }
        }

        internal string[] GetLastWriteSequence()
        {
            lock (_lastWriteSequence)
            {
                return _lastWriteSequence.ToArray();
            }
        }

        // DnsFlushResolverCache() + Dnscache servisine best-effort SERVICE_CONTROL_PARAMCHANGE (0x06) bildirimi.
        internal static void FlushAndNotifySystemDns()
        {
            try { DnsFlushResolverCache(); }
            catch { }

            TryNotifyDnscacheParamChange();
        }

        internal static void TryNotifyDnscacheParamChange()
        {
            IntPtr hScm = IntPtr.Zero;
            IntPtr hSvc = IntPtr.Zero;
            try
            {
                hScm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
                if (hScm == IntPtr.Zero) return;

                hSvc = OpenServiceW(hScm, "Dnscache", SERVICE_PAUSE_CONTINUE);
                if (hSvc == IntPtr.Zero) return;

                SERVICE_STATUS status;
                ControlService(hSvc, SERVICE_CONTROL_PARAMCHANGE, out status);
            }
            catch
            {
            }
            finally
            {
                if (hSvc != IntPtr.Zero) { try { CloseServiceHandle(hSvc); } catch { } }
                if (hScm != IntPtr.Zero) { try { CloseServiceHandle(hScm); } catch { } }
            }
        }

        // Test araciyla bir alt anahtarin gercekten Windows cekirdeginde REG_OPTION_VOLATILE olup olmadigini kanitlar:
        // Windows NT cekirdegi volatile bir anahtarin altinda non-volatile alt anahtar acilmasini ERROR_CHILD_MUST_BE_VOLATILE (1021) ile reddeder.
        internal bool ProbeRuleKeyIsKernelVolatile()
        {
            IntPtr hParent;
            int rc = RegOpenKeyExW(_hiveRoot, _policyConfigSubKey, 0u, KEY_READ_WRITE, out hParent);
            if (rc != ERROR_SUCCESS) return false;
            try
            {
                IntPtr hRule;
                rc = RegOpenKeyExW(hParent, OwnedSubKeyName, 0u, KEY_READ_WRITE, out hRule);
                if (rc != ERROR_SUCCESS) return false;
                try
                {
                    IntPtr hProbe;
                    uint disp;
                    int probeRc = RegCreateKeyExW(
                        hRule,
                        "_VolatileProbe",
                        0u,
                        null,
                        REG_OPTION_NON_VOLATILE,
                        KEY_READ_WRITE,
                        IntPtr.Zero,
                        out hProbe,
                        out disp);
                    if (probeRc == ERROR_CHILD_MUST_BE_VOLATILE)
                        return true;

                    if (probeRc == ERROR_SUCCESS)
                    {
                        if (hProbe != IntPtr.Zero) RegCloseKey(hProbe);
                        DeleteSubKeySafe(hRule, "_VolatileProbe");
                    }
                    return false;
                }
                finally
                {
                    RegCloseKey(hRule);
                }
            }
            finally
            {
                RegCloseKey(hParent);
            }
        }

        public void Apply(DomainRules rules)
        {
            ApplyCatchAll(null, rules);
        }

        // Not: failoverServers parametresi bilerek NRPT'ye YAZILMAZ.
        // Windows Dnscache ServerPriorityTimeLimit (15 dk) nedeniyle ikincil filtresiz DNS'e
        // gecis yapip reklam engelleyiciyi sessizce devre disi (fail-open) birakamamali.
        public void ApplyCatchAll(string[] failoverServers, DomainRules rulesForLegacyFallback)
        {
            // 1. Kurumsal Grup Ilkesi (GPO) altinda etkin NRPT kurali varsa yerel NRPT ezilecegi icin reddet.
            if (HasActiveGpoPolicies())
            {
                throw new InvalidOperationException(
                    "Kurumsal Grup İlkesi (GPO) DNS kuralları etkin olduğu için yerel NRPT uygulanamaz. Hiçbir ayar değiştirilmedi.");
            }

            // 2. Onceki oturumdan veya eski surumden kalan EtoDPX kurallari varsa guvenle temizle.
            Restore();

            // 3. Ust kapsayici anahtari ac veya olustur (ust anahtar kalici olmali ki altinda volatile acilabilsin).
            IntPtr hParent = IntPtr.Zero;
            uint parentDisp;
            int rc = RegCreateKeyExW(
                _hiveRoot,
                _policyConfigSubKey,
                0u,
                null,
                REG_OPTION_NON_VOLATILE,
                KEY_READ_WRITE,
                IntPtr.Zero,
                out hParent,
                out parentDisp);
            if (rc != ERROR_SUCCESS)
                throw CreateWin32Error("NRPT kayıt dizini açılamadı", rc);

            try
            {
                // 4. Baska bir yazilimin (VPN Global DNS, WARP vb.) kok '.' kurali var mi kontrol et.
                // Kurumsal veya VPN split-DNS kurallari (.vpn.internal, .sirket.local) kok '.' icermedigi icin korunur.
                List<string> subKeys = EnumSubKeyNames(hParent);
                for (int i = 0; i < subKeys.Count; i++)
                {
                    string subName = subKeys[i];
                    NrptKeyData existing;
                    if (!TryReadRuleKey(hParent, subName, out existing)) continue;
                    if (!existing.IsOwnedByEtodpx && ContainsRootNamespace(existing.Namespaces))
                    {
                        throw new InvalidOperationException(
                            "Mevcut kök (.) DNS ilkesi var. AdBlocker hiçbir kuralı değiştirmedi.");
                    }
                }

                // 5. Olusturmadan hemen once ayni adli alt anahtar kalmissa sil (kalici anahtarin sessizce yeniden acilmasini onle).
                DeleteSubKeySafe(hParent, OwnedSubKeyName);

                string[] ns = new[] { "." };
                string stamp = ComputeStamp(ns, LoopbackDnsOnly);
                IntPtr hRule = IntPtr.Zero;
                uint ruleOptions = _useVolatile ? REG_OPTION_VOLATILE : REG_OPTION_NON_VOLATILE;
                uint ruleDisp;

                int rcRule = RegCreateKeyExW(
                    hParent,
                    OwnedSubKeyName,
                    0u,
                    null,
                    ruleOptions,
                    KEY_READ_WRITE,
                    IntPtr.Zero,
                    out hRule,
                    out ruleDisp);
                if (rcRule != ERROR_SUCCESS)
                    throw CreateWin32Error("Geçici NRPT kural anahtarı oluşturulamadı", rcRule);

                _lastRuleDisposition = ruleDisp;

                // REG_CREATED_NEW_KEY (1) dogrulamasi: onceden var olan kalici anahtar yeniden acilmis olamaz.
                if (ruleDisp != REG_CREATED_NEW_KEY)
                {
                    RegCloseKey(hRule);
                    DeleteSubKeySafe(hParent, OwnedSubKeyName);
                    throw new InvalidOperationException(
                        "Geçici NRPT anahtarı yeni oluşturulamadı (mevcut kalıcı anahtar algılandı).");
                }

                try
                {
                    lock (_lastWriteSequence)
                    {
                        _lastWriteSequence.Clear();
                    }

                    // Dnscache kismi okuma yarisini onlemek icin ConfigOptions=0x8 KESINLIKLE EN SON yazilir.
                    WriteDword(hRule, "Version", 2u);
                    WriteMultiString(hRule, "Name", ns);
                    WriteString(hRule, "GenericDNSServers", LoopbackDnsOnly);
                    WriteString(hRule, "DisplayName", RuleTitleV2);
                    WriteString(hRule, "Comment", stamp);
                    WriteDword(hRule, "ConfigOptions", ConfigOptionsGenericDns);
                }
                catch
                {
                    RegCloseKey(hRule);
                    hRule = IntPtr.Zero;
                    DeleteSubKeySafe(hParent, OwnedSubKeyName);
                    throw;
                }
                finally
                {
                    if (hRule != IntPtr.Zero) RegCloseKey(hRule);
                }

                // 6. Geri okuyup dogrula.
                NrptKeyData verify;
                if (!TryReadRuleKey(hParent, OwnedSubKeyName, out verify) ||
                    !verify.IsOwnedByEtodpx ||
                    !IsActiveV2RuleIntact(verify))
                {
                    DeleteSubKeySafe(hParent, OwnedSubKeyName);
                    throw new InvalidOperationException("NRPT kuralı doğrulama okuması başarısız oldu.");
                }

                _flushAndNotify();
                if (IsProductionHklmTarget)
                {
                    WaitForEffectiveLoopbackCatchAll(true, 500);
                }
            }
            finally
            {
                if (hParent != IntPtr.Zero) RegCloseKey(hParent);
            }
        }

        // EtoDPX sahiplik isaretini (alt anahtar adi, DisplayName veya Comment icinde EtoDPX/etodpx oneki)
        // tasiyan tum kurallari (Faz 0 Sort-Object siralamali eski kurallar dahil) kilitlemeden guvenle temizler.
        // Bu isaretleri tasimayan yabanci kurallara (Tailscale, kurumsal NRPT vb.) kesinlikle dokunmaz.
        public void Restore()
        {
            IntPtr hParent;
            int rc = RegOpenKeyExW(_hiveRoot, _policyConfigSubKey, 0u, KEY_READ_WRITE, out hParent);
            if (rc == ERROR_FILE_NOT_FOUND) return;
            if (rc != ERROR_SUCCESS)
                throw CreateWin32Error("NRPT kayıt anahtarı geri alma için açılamadı", rc);

            bool removed = false;
            int remainingOwned = 0;

            try
            {
                List<string> subKeys = EnumSubKeyNames(hParent);
                for (int i = 0; i < subKeys.Count; i++)
                {
                    string sub = subKeys[i];
                    NrptKeyData data;
                    bool readable = TryReadRuleKey(hParent, sub, out data);
                    bool owned = readable ? data.IsOwnedByEtodpx : IsEtodpxSubKeyName(sub);
                    if (!owned) continue;

                    if (DeleteSubKeySafe(hParent, sub))
                        removed = true;
                    else
                        remainingOwned++;
                }
            }
            finally
            {
                RegCloseKey(hParent);
            }

            if (removed)
            {
                _flushAndNotify();
                if (IsProductionHklmTarget)
                {
                    WaitForEffectiveLoopbackCatchAll(false, 350);
                }
            }

            if (remainingOwned > 0)
            {
                throw new InvalidOperationException("EtoDPX NRPT kuralları tamamen silinemedi.");
            }
        }

        public DnsPolicyHealth CheckHealth()
        {
            if (HasActiveGpoPolicies())
                return DnsPolicyHealth.Overridden;

            IntPtr hParent;
            int rc = RegOpenKeyExW(_hiveRoot, _policyConfigSubKey, 0u, KEY_READ, out hParent);
            if (rc == ERROR_FILE_NOT_FOUND)
                return DnsPolicyHealth.Missing;
            if (rc != ERROR_SUCCESS)
                return DnsPolicyHealth.Missing;

            try
            {
                List<string> subKeys = EnumSubKeyNames(hParent);
                int ownedCount = 0;
                bool foreignRoot = false;

                for (int i = 0; i < subKeys.Count; i++)
                {
                    string sub = subKeys[i];
                    NrptKeyData data;
                    if (!TryReadRuleKey(hParent, sub, out data)) continue;
                    if (data.IsOwnedByEtodpx)
                    {
                        ownedCount++;
                        if (!IsActiveV2RuleIntact(data))
                        {
                            return DnsPolicyHealth.Tampered;
                        }
                    }
                    else if (ContainsRootNamespace(data.Namespaces))
                    {
                        foreignRoot = true;
                    }
                }

                if (ownedCount == 0) return DnsPolicyHealth.Missing;
                if (foreignRoot || ownedCount > 1) return DnsPolicyHealth.Overridden;
                return DnsPolicyHealth.Healthy;
            }
            finally
            {
                RegCloseKey(hParent);
            }
        }

        // Salt okunur GPO denetimi: GPO anahtarlarina ASLA yazmaz ve silmez.
        internal bool HasActiveGpoPolicies()
        {
            if (string.IsNullOrEmpty(_gpoPolicySubKey)) return false;

            IntPtr hGpo;
            int rc = RegOpenKeyExW(_hiveRoot, _gpoPolicySubKey, 0u, KEY_READ, out hGpo);
            if (rc != ERROR_SUCCESS) return false;

            try
            {
                List<string> subKeys = EnumSubKeyNames(hGpo);
                return subKeys.Count > 0;
            }
            finally
            {
                RegCloseKey(hGpo);
            }
        }

        internal static string ComputeStamp(string[] namespaces, string genericServers)
        {
            var sorted = new List<string>();
            if (namespaces != null)
            {
                for (int i = 0; i < namespaces.Length; i++)
                {
                    if (!string.IsNullOrEmpty(namespaces[i]))
                        sorted.Add(namespaces[i]);
                }
            }
            sorted.Sort(StringComparer.OrdinalIgnoreCase);

            string serversNormalized = NormalizeServerList(genericServers, ',');
            string payload = string.Join(",", sorted.ToArray()) + "|" + serversNormalized;
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(payload));
                return OwnerPrefix + Convert.ToBase64String(hash);
            }
        }

        private static string NormalizeServerList(string raw, char separator)
        {
            if (string.IsNullOrEmpty(raw)) return string.Empty;
            string[] parts = raw.Split(new[] { ';', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            return string.Join(separator.ToString(), parts);
        }

        private static bool IsActiveV2RuleIntact(NrptKeyData data)
        {
            if (!string.Equals(data.DisplayName, RuleTitleV2, StringComparison.Ordinal))
                return false;
            if (data.ConfigOptions != ConfigOptionsGenericDns)
                return false;
            if (!ContainsRootNamespace(data.Namespaces))
                return false;
            if (!string.Equals(data.GenericDnsServers, LoopbackDnsOnly, StringComparison.Ordinal))
                return false;

            string expectedStamp = ComputeStamp(data.Namespaces, data.GenericDnsServers);
            return string.Equals(data.Comment, expectedStamp, StringComparison.Ordinal);
        }

        private static bool IsEtodpxSubKeyName(string subKeyName)
        {
            if (string.IsNullOrEmpty(subKeyName)) return false;
            return string.Equals(subKeyName, OwnedSubKeyName, StringComparison.OrdinalIgnoreCase) ||
                   subKeyName.StartsWith("etodpx", StringComparison.OrdinalIgnoreCase);
        }

        private static bool HasEtodpxOwnershipMarker(string subKeyName, string displayName, string comment)
        {
            if (IsEtodpxSubKeyName(subKeyName)) return true;
            if (!string.IsNullOrEmpty(displayName) &&
                displayName.StartsWith("EtoDPX", StringComparison.OrdinalIgnoreCase))
                return true;
            if (!string.IsNullOrEmpty(comment) &&
                (comment.StartsWith(OwnerPrefix, StringComparison.OrdinalIgnoreCase) ||
                 comment.StartsWith("etodpx-", StringComparison.OrdinalIgnoreCase)))
                return true;
            return false;
        }

        private static bool ContainsRootNamespace(string[] namespaces)
        {
            if (namespaces == null) return false;
            for (int i = 0; i < namespaces.Length; i++)
            {
                if (string.Equals(namespaces[i], ".", StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        private struct NrptKeyData
        {
            public uint Version;
            public uint ConfigOptions;
            public string[] Namespaces;
            public string GenericDnsServers;
            public string DisplayName;
            public string Comment;
            public bool IsOwnedByEtodpx;
        }

        private static bool TryReadRuleKey(IntPtr hParent, string subKeyName, out NrptKeyData data)
        {
            data = new NrptKeyData();
            IntPtr hSub;
            int rc = RegOpenKeyExW(hParent, subKeyName, 0u, KEY_READ, out hSub);
            if (rc != ERROR_SUCCESS) return false;

            try
            {
                uint ver;
                if (TryReadDword(hSub, "Version", out ver)) data.Version = ver;
                uint cfg;
                if (TryReadDword(hSub, "ConfigOptions", out cfg)) data.ConfigOptions = cfg;

                data.Namespaces = ReadMultiString(hSub, "Name");
                data.GenericDnsServers = ReadString(hSub, "GenericDNSServers") ?? string.Empty;
                data.DisplayName = ReadString(hSub, "DisplayName") ?? string.Empty;
                data.Comment = ReadString(hSub, "Comment") ?? string.Empty;
                data.IsOwnedByEtodpx = HasEtodpxOwnershipMarker(subKeyName, data.DisplayName, data.Comment);
                return true;
            }
            finally
            {
                RegCloseKey(hSub);
            }
        }

        private static List<string> EnumSubKeyNames(IntPtr hKey)
        {
            var list = new List<string>();
            uint index = 0u;
            var sb = new StringBuilder(260);
            while (true)
            {
                uint len = (uint)sb.Capacity;
                long lastWrite;
                int rc = RegEnumKeyExW(hKey, index, sb, ref len, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out lastWrite);
                if (rc == ERROR_NO_MORE_ITEMS) break;
                if (rc == ERROR_MORE_DATA)
                {
                    sb.Capacity = (int)len + 16;
                    continue;
                }
                if (rc != ERROR_SUCCESS) break;
                list.Add(sb.ToString(0, (int)len));
                index++;
            }
            return list;
        }

        private static bool DeleteSubKeySafe(IntPtr hParent, string subKeyName)
        {
            int rc = RegDeleteTreeW(hParent, subKeyName);
            if (rc == ERROR_SUCCESS || rc == ERROR_FILE_NOT_FOUND) return true;
            rc = RegDeleteKeyExW(hParent, subKeyName, KEY_WOW64_64KEY, 0u);
            return rc == ERROR_SUCCESS || rc == ERROR_FILE_NOT_FOUND;
        }

        private void RecordWrite(string valueName)
        {
            lock (_lastWriteSequence)
            {
                _lastWriteSequence.Add(valueName);
            }
        }

        private void WriteDword(IntPtr hKey, string name, uint value)
        {
            byte[] bytes = BitConverter.GetBytes(value);
            int rc = RegSetValueExW(hKey, name, 0u, REG_DWORD, bytes, 4u);
            if (rc != ERROR_SUCCESS) throw CreateWin32Error(name + " değeri yazılamadı", rc);
            RecordWrite(name);
        }

        private void WriteString(IntPtr hKey, string name, string value)
        {
            string s = (value ?? string.Empty) + "\0";
            byte[] bytes = Encoding.Unicode.GetBytes(s);
            int rc = RegSetValueExW(hKey, name, 0u, REG_SZ, bytes, (uint)bytes.Length);
            if (rc != ERROR_SUCCESS) throw CreateWin32Error(name + " değeri yazılamadı", rc);
            RecordWrite(name);
        }

        private void WriteMultiString(IntPtr hKey, string name, string[] values)
        {
            var sb = new StringBuilder();
            if (values != null)
            {
                for (int i = 0; i < values.Length; i++)
                {
                    if (!string.IsNullOrEmpty(values[i]))
                    {
                        sb.Append(values[i]);
                        sb.Append('\0');
                    }
                }
            }
            sb.Append('\0');
            byte[] bytes = Encoding.Unicode.GetBytes(sb.ToString());
            int rc = RegSetValueExW(hKey, name, 0u, REG_MULTI_SZ, bytes, (uint)bytes.Length);
            if (rc != ERROR_SUCCESS) throw CreateWin32Error(name + " değeri yazılamadı", rc);
            RecordWrite(name);
        }

        private static bool TryReadDword(IntPtr hKey, string name, out uint value)
        {
            value = 0u;
            uint type;
            uint size = 4u;
            byte[] buf = new byte[4];
            int rc = RegQueryValueExW(hKey, name, IntPtr.Zero, out type, buf, ref size);
            if (rc != ERROR_SUCCESS || type != REG_DWORD || size < 4u) return false;
            value = BitConverter.ToUInt32(buf, 0);
            return true;
        }

        private static string ReadString(IntPtr hKey, string name)
        {
            uint type;
            uint size = 0u;
            int rc = RegQueryValueExW(hKey, name, IntPtr.Zero, out type, null, ref size);
            if (rc != ERROR_SUCCESS || (type != REG_SZ && type != 2u) || size < 2u) return null;

            byte[] buf = new byte[size];
            rc = RegQueryValueExW(hKey, name, IntPtr.Zero, out type, buf, ref size);
            if (rc != ERROR_SUCCESS) return null;

            string s = Encoding.Unicode.GetString(buf, 0, (int)size);
            int nul = s.IndexOf('\0');
            return nul >= 0 ? s.Substring(0, nul) : s;
        }

        private static string[] ReadMultiString(IntPtr hKey, string name)
        {
            uint type;
            uint size = 0u;
            int rc = RegQueryValueExW(hKey, name, IntPtr.Zero, out type, null, ref size);
            if (rc != ERROR_SUCCESS || type != REG_MULTI_SZ || size < 2u) return new string[0];

            byte[] buf = new byte[size];
            rc = RegQueryValueExW(hKey, name, IntPtr.Zero, out type, buf, ref size);
            if (rc != ERROR_SUCCESS) return new string[0];

            string all = Encoding.Unicode.GetString(buf, 0, (int)size);
            string[] rawParts = all.Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
            return rawParts;
        }

        private static InvalidOperationException CreateWin32Error(string prefix, int win32Code)
        {
            return new InvalidOperationException(prefix + " (Win32 " + win32Code + ": " +
                new Win32Exception(win32Code).Message + ").");
        }
    }

    // CreateProcessW(bInheritHandles = false, CREATE_NO_WINDOW) ile sifir soket mirasli bekci oturumu.
    internal sealed class GuardianProcessSession : IDisposable
    {
        private const uint CREATE_NO_WINDOW = 0x08000000u;
        private const uint WAIT_OBJECT_0 = 0x00000000u;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFOW
        {
            public uint cb;
            public string lpReserved;
            public string lpDesktop;
            public string lpTitle;
            public uint dwX;
            public uint dwY;
            public uint dwXSize;
            public uint dwYSize;
            public uint dwXCountChars;
            public uint dwYCountChars;
            public uint dwFillAttribute;
            public uint dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public uint dwProcessId;
            public uint dwThreadId;
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool CreateProcessW(
            string lpApplicationName,
            StringBuilder lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string lpCurrentDirectory,
            ref STARTUPINFOW lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern uint WaitForMultipleObjects(uint nCount, IntPtr[] lpHandles, bool bWaitAll, uint dwMilliseconds);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        private IntPtr _hProcess;
        private readonly int _processId;
        private EventWaitHandle _stopEvent;
        private EventWaitHandle _readyEvent;

        private GuardianProcessSession(IntPtr hProcess, int processId, EventWaitHandle stopEvent, EventWaitHandle readyEvent)
        {
            _hProcess = hProcess;
            _processId = processId;
            _stopEvent = stopEvent;
            _readyEvent = readyEvent;
        }

        internal int ProcessId { get { return _processId; } }

        internal bool IsAlive
        {
            get
            {
                if (_hProcess == IntPtr.Zero) return false;
                return WaitForSingleObject(_hProcess, 0u) != WAIT_OBJECT_0;
            }
        }

        // CommandLineToArgvW kurali: tirnaktan hemen once gelen ters bolu cizgileri ikiye katlanmalidir.
        // AppDomain.BaseDirectory her zaman '\' ile biter; kacissiz "C:\...\bin\" yazimi kapanis tirnagini
        // yutar ve bekciye sonunda " bulunan gecersiz bir yol gider.
        internal static string QuoteArgument(string value)
        {
            var sb = new StringBuilder("\"");
            int slashes = 0;
            foreach (char c in value ?? string.Empty)
            {
                if (c == '\\')
                {
                    slashes++;
                    continue;
                }
                sb.Append('\\', c == '"' ? slashes * 2 + 1 : slashes);
                slashes = 0;
                sb.Append(c);
            }
            return sb.Append('\\', slashes * 2).Append('"').ToString();
        }

        internal static GuardianProcessSession StartAndWaitReady(
            string exePath, int parentPid, string testHkcuSubKey, string journalDir, int readyTimeoutMs)
        {
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
                throw new InvalidOperationException("Çökme bekçisi yürütülebilir dosyası bulunamadı.");

            string sessionToken = Guid.NewGuid().ToString("N");
            EventWaitHandle stopEvt = null;
            EventWaitHandle readyEvt = null;
            IntPtr hProcess = IntPtr.Zero;

            try
            {
                stopEvt = new EventWaitHandle(
                    false, EventResetMode.ManualReset, NrptCrashGuardian.BuildStopEventName(parentPid, sessionToken));
                readyEvt = new EventWaitHandle(
                    false, EventResetMode.ManualReset, NrptCrashGuardian.BuildReadyEventName(parentPid, sessionToken));

                var cmd = new StringBuilder();
                cmd.Append('"').Append(exePath).Append("\" --koruyucu ")
                   .Append(parentPid.ToString(CultureInfo.InvariantCulture))
                   .Append(" --oturum ").Append(sessionToken);

                if (!string.IsNullOrEmpty(testHkcuSubKey))
                {
                    cmd.Append(" --test-hkcu ").Append(QuoteArgument(testHkcuSubKey));
                }
                if (!string.IsNullOrEmpty(journalDir))
                {
                    cmd.Append(" --test-gunluk ").Append(QuoteArgument(journalDir));
                }

                var si = new STARTUPINFOW();
                si.cb = (uint)Marshal.SizeOf(typeof(STARTUPINFOW));
                PROCESS_INFORMATION pi;
                string workDir = Path.GetDirectoryName(exePath);

                // bInheritHandles = false + CREATE_NO_WINDOW: port 53 ve DoH soketleri ASLA bekciye miras kalmaz.
                bool ok = CreateProcessW(
                    exePath,
                    cmd,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    CREATE_NO_WINDOW,
                    IntPtr.Zero,
                    workDir,
                    ref si,
                    out pi);

                if (!ok)
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new InvalidOperationException(
                        "Çökme bekçisi CreateProcessW ile başlatılamadı (Win32 " + err + ").");
                }

                if (pi.hThread != IntPtr.Zero)
                    CloseHandle(pi.hThread);

                hProcess = pi.hProcess;
                IntPtr hReady = readyEvt.SafeWaitHandle.DangerousGetHandle();
                IntPtr[] waitHandles = new[] { hProcess, hReady };
                uint timeout = (uint)(readyTimeoutMs > 0 ? readyTimeoutMs : 2000);
                uint waitRc = WaitForMultipleObjects(2u, waitHandles, false, timeout);

                // Bekci yalnizca OpenProcess(SYNCHRONIZE) basarili olduktan sonra Ready olayini set eder.
                if (waitRc != WAIT_OBJECT_0 + 1u || WaitForSingleObject(hProcess, 0u) == WAIT_OBJECT_0)
                {
                    throw new InvalidOperationException(
                        "Çökme bekçisi hazır durumuna geçemedi; güvenlik nedeniyle NRPT yazılmadı.");
                }

                return new GuardianProcessSession(hProcess, (int)pi.dwProcessId, stopEvt, readyEvt);
            }
            catch
            {
                if (stopEvt != null)
                {
                    try { stopEvt.Set(); } catch { }
                }
                if (hProcess != IntPtr.Zero)
                {
                    if (WaitForSingleObject(hProcess, 200u) != WAIT_OBJECT_0)
                    {
                        try { TerminateProcess(hProcess, 0u); } catch { }
                        WaitForSingleObject(hProcess, 200u);
                    }
                    CloseHandle(hProcess);
                }
                if (readyEvt != null) { try { readyEvt.Dispose(); } catch { } }
                if (stopEvt != null) { try { stopEvt.Dispose(); } catch { } }
                throw;
            }
        }

        public void Dispose()
        {
            if (_stopEvent != null)
            {
                try { _stopEvent.Set(); } catch { }
            }

            IntPtr h = Interlocked.Exchange(ref _hProcess, IntPtr.Zero);
            if (h != IntPtr.Zero)
            {
                try
                {
                    if (WaitForSingleObject(h, 500u) != WAIT_OBJECT_0)
                    {
                        try { TerminateProcess(h, 0u); } catch { }
                        WaitForSingleObject(h, 500u);
                    }
                }
                finally
                {
                    CloseHandle(h);
                }
            }

            if (_readyEvent != null)
            {
                try { _readyEvent.Dispose(); } catch { }
                _readyEvent = null;
            }
            if (_stopEvent != null)
            {
                try { _stopEvent.Dispose(); } catch { }
                _stopEvent = null;
            }
        }
    }

    // taskkill /F ve anlik cokme bekcisi (--koruyucu <parentPid>).
    // OpenProcess(SYNCHRONIZE) + WaitForMultipleObjects(INFINITE) ile %0 CPU'da ana sureci bekler.
    internal static class NrptCrashGuardian
    {
        private const uint SYNCHRONIZE = 0x00100000u;
        private const uint INFINITE = 0xFFFFFFFFu;
        private const uint WAIT_OBJECT_0 = 0x00000000u;

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern uint WaitForMultipleObjects(uint nCount, IntPtr[] lpHandles, bool bWaitAll, uint dwMilliseconds);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        internal static string BuildStopEventName(int parentPid)
        {
            return BuildStopEventName(parentPid, null);
        }

        internal static string BuildStopEventName(int parentPid, string sessionToken)
        {
            string baseName = @"Local\etodpx-guardian-stop-" + parentPid.ToString(CultureInfo.InvariantCulture);
            return string.IsNullOrEmpty(sessionToken) ? baseName : (baseName + "-" + sessionToken);
        }

        internal static string BuildReadyEventName(int parentPid)
        {
            return BuildReadyEventName(parentPid, null);
        }

        internal static string BuildReadyEventName(int parentPid, string sessionToken)
        {
            string baseName = @"Local\etodpx-guardian-ready-" + parentPid.ToString(CultureInfo.InvariantCulture);
            return string.IsNullOrEmpty(sessionToken) ? baseName : (baseName + "-" + sessionToken);
        }

        internal static int RunGuardianMain(int parentPid, string sessionToken, INrptPolicyBackend backend, string journalDirectory)
        {
            if (parentPid <= 0 || backend == null) return 2;

            // Gunluk yolu Ready'den ONCE dogrulanir: gecersizse el sikisma basarisiz olur ve ana surec
            // NRPT'yi hic yazmaz. Cokme anina birakilan hata, temizligi yapmadan bekciyi dusururdu.
            DnsJournal journal = null;
            if (!string.IsNullOrEmpty(journalDirectory))
            {
                try { journal = new DnsJournal(journalDirectory); }
                catch (ArgumentException) { return 5; }
            }

            // Kapanis sirasinda ana surecten (0x3FF) SONRA sonlanmak icin gec kapanis onceligi (0x100).
            try { Win32HandleIsolation.SetProcessShutdownParameters(0x100u, 0u); }
            catch { }

            // OpenProcess basarisizsa NRPT'ye KESINLIKLE dokunmadan hata koduyla cik (Ready set edilmez).
            IntPtr hParent = OpenProcess(SYNCHRONIZE, false, (uint)parentPid);
            if (hParent == IntPtr.Zero)
                return 3;

            try
            {
                using (var stopEvent = new EventWaitHandle(
                    false, EventResetMode.ManualReset, BuildStopEventName(parentPid, sessionToken)))
                {
                    if (stopEvent.WaitOne(0))
                        return 0;

                    using (var readyEvent = new EventWaitHandle(
                        false, EventResetMode.ManualReset, BuildReadyEventName(parentPid, sessionToken)))
                    {
                        readyEvent.Set();
                    }

                    IntPtr hStop = stopEvent.SafeWaitHandle.DangerousGetHandle();
                    IntPtr[] handles = new[] { hParent, hStop };
                    uint waitResult = WaitForMultipleObjects(2u, handles, false, INFINITE);

                    // WAIT_OBJECT_0 + 1: Ana surec _policy.Restore() tamamlandiktan sonra temiz kapanis sinyali verdi.
                    if (waitResult == WAIT_OBJECT_0 + 1u)
                        return 0;

                    // Beklenmeyen WAIT_FAILED durumunda ana surec hala yasiyorsa canli NRPT kuralina dokunma.
                    if (waitResult != WAIT_OBJECT_0 && WaitForSingleObject(hParent, 0u) != WAIT_OBJECT_0)
                        return 4;

                    // Ana surec beklenmedik sekilde sonlandi (taskkill /F veya cokme): aninda temizle!
                    // Once NRPT silinir; gunluk yalnizca kayittir ve hatasi temizligi engelleyemez.
                    Exception restoreError = null;
                    try { backend.Restore(); }
                    catch (Exception ex) { restoreError = ex; }

                    if (journal != null)
                    {
                        try
                        {
                            if (restoreError == null)
                                journal.MarkRecoveredByGuardian(null);
                            else
                                journal.MarkFault(null, "Bekçi kurtarma hatası: " + restoreError.Message);
                        }
                        catch { }
                    }
                    return restoreError == null ? 0 : 1;
                }
            }
            finally
            {
                CloseHandle(hParent);
            }
        }
    }

    // Hem konsol kipinde (Console.ReadKey blokluyken) hem tepsi kipinde ayri bir arka plan STA
    // is parcaciginda yasayan gizli ust-seviye Win32 mesaj penceresi.
    // - WM_QUERYENDSESSION: erken temizlik YAPMAZ (baska uygulama kapanisi iptal ederse koruma bozulmaz), yalnizca 1 doner.
    // - WM_ENDSESSION (wParam != 0): gercek zaman sinirli surec ici temizligi calistirir.
    // - WM_POWERBROADCAST (PBT_APMRESUMEAUTOMATIC / PBT_APMRESUMESUSPEND): uyku / Fast Startup donusunu yakalar.
    internal sealed class ShutdownMessageForm : Form
    {
        internal const int WM_QUERYENDSESSION = 0x0011;
        internal const int WM_ENDSESSION = 0x0016;
        internal const int WM_POWERBROADCAST = 0x0218;
        internal const int PBT_APMRESUMESUSPEND = 0x0007;
        internal const int PBT_APMRESUMEAUTOMATIC = 0x0012;

        private readonly Action _onPowerResume;
        private readonly Action _onEndSession;

        internal ShutdownMessageForm(Action onPowerResume, Action onEndSession)
        {
            _onPowerResume = onPowerResume;
            _onEndSession = onEndSession;
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.None;
            WindowState = FormWindowState.Minimized;
            Size = new Size(1, 1);
            CreateHandle();
        }

        protected override void SetVisibleCore(bool value)
        {
            base.SetVisibleCore(false);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_QUERYENDSESSION)
            {
                m.Result = new IntPtr(1);
                return;
            }
            if (m.Msg == WM_ENDSESSION)
            {
                if (m.WParam != IntPtr.Zero && _onEndSession != null)
                {
                    try { _onEndSession(); } catch { }
                }
                m.Result = IntPtr.Zero;
                return;
            }
            if (m.Msg == WM_POWERBROADCAST)
            {
                long code = m.WParam.ToInt64();
                if ((code == PBT_APMRESUMEAUTOMATIC || code == PBT_APMRESUMESUSPEND) && _onPowerResume != null)
                {
                    try { _onPowerResume(); } catch { }
                }
                m.Result = new IntPtr(1);
                return;
            }
            base.WndProc(ref m);
        }
    }

    // Konsol ve tepsi kiplerinin tamaminda kesintisiz aktif kalan arka plan STA Win32 mesaj dongusu.
    internal sealed class LifecycleMessagePump : IDisposable
    {
        private readonly Action _onPowerResume;
        private readonly Action _onEndSession;
        private readonly ManualResetEventSlim _ready = new ManualResetEventSlim(false);
        private readonly Thread _thread;
        private volatile ShutdownMessageForm _form;
        private IntPtr _hwnd;
        private int _disposed;

        internal LifecycleMessagePump(Action onPowerResume, Action onEndSession)
        {
            _onPowerResume = onPowerResume;
            _onEndSession = onEndSession;
            _thread = new Thread(PumpLoop);
            _thread.IsBackground = true;
            _thread.Name = "EtodpxLifecycleStaPump";
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            _ready.Wait(2000);
        }

        internal IntPtr WindowHandle { get { return _hwnd; } }

        private void PumpLoop()
        {
            ShutdownMessageForm form = null;
            try
            {
                form = new ShutdownMessageForm(_onPowerResume, _onEndSession);
                _form = form;
                _hwnd = form.Handle;
                _ready.Set();
                Application.Run();
            }
            catch
            {
                _ready.Set();
            }
            finally
            {
                _hwnd = IntPtr.Zero;
                _form = null;
                if (form != null)
                {
                    try { form.Dispose(); } catch { }
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            ShutdownMessageForm form = _form;
            if (form != null && form.IsHandleCreated)
            {
                try
                {
                    form.BeginInvoke(new Action(Application.ExitThread));
                }
                catch { }
            }

            try { _thread.Join(1000); } catch { }
            try { _ready.Dispose(); } catch { }
        }
    }
}
