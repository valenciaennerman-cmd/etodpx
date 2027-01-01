param(
    [switch]$AllowNonAdminPreFlight
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
# .NET varsayilan olarak cozulen IP'yi 120 sn saklar; her HTTPS denemesi o anki sistem DNS durumunu kullanmali.
[Net.ServicePointManager]::DnsRefreshTimeout = 0
# etodpx-terminal.exe UTF-8 yazar; OEM kod sayfasinda yakalanan hata metinleri bozulmasin.
try { [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false) } catch { }

$RepoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
Set-Location $RepoRoot

$NrptRegPath = 'HKLM:\SYSTEM\CurrentControlSet\Services\Dnscache\Parameters\DnsPolicyConfig'
$EtodpxRuleGuid = '{20C4FEBA-1E87-46D0-9474-970520EE7689}'
$EtodpxOwnerPrefix = 'etodpx-20c4feba-1e87-46d0-9474-970520ee7689/'
$HostsFilePath = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$RootStarterList = Join-Path $RepoRoot 'adblock.txt'
$BinDir = Join-Path $RepoRoot 'bin'
$TerminalExe = Join-Path $BinDir 'etodpx-terminal.exe'
$ReportPath = Join-Path $RepoRoot 'PHASE3_LIVE_REPORT.md'
$Phase2ReportPath = Join-Path $RepoRoot 'PHASE2_REPORT.md'

# Hem 24 kurallik baslangic listesinde hem ~240k+ HaGeZi Multi PRO listesinde engelli olan
# ve gercek genel DNS'te (1.1.1.1) canli A kaydi bulunan dogrulanmis reklam alan adlari.
# Not: HaGeZi listeleri kok 'doubleclick.net' yerine alt alan adlarini ('static.doubleclick.net', 'g.doubleclick.net' vb.) engeller.
$BlockedTestDomains = @('static.doubleclick.net', 'pagead2.googlesyndication.com')

$script:Results = New-Object System.Collections.Generic.List[object]
$script:Metrics = @{}
$script:DeadmanLeaseFile = $null

function Add-GateResult([string]$Gate, [string]$Check, [string]$Status, [string]$Detail) {
    $obj = [pscustomobject]@{
        Gate   = $Gate
        Check  = $Check
        Status = $Status
        Detail = $Detail
    }
    $script:Results.Add($obj)
    $color = switch ($Status) {
        'PASS'               { 'Green' }
        'ELEVATION_REQUIRED' { 'Yellow' }
        default              { 'Red' }
    }
    Write-Host ("  [{0}] [{1}] {2} — {3}" -f $Status, $Gate, $Check, $Detail) -ForegroundColor $color
    if ($Status -eq 'FAIL') {
        throw "CANLI KABUL KONTROLU BASARISIZ [$Gate - $Check]: $Detail"
    }
    # Her basarili kontrol ilerleme kanitidir: 90 sn'lik sigorta suresini bastan baslat.
    if ($null -ne $script:DeadmanLeaseFile) {
        [IO.File]::WriteAllText($script:DeadmanLeaseFile, $Check)
    }
}

function Get-FileSha256([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return '' }
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Get-ProtectedFilesGitDiff() {
    # safe.directory: yukseltilmis oturumda sahiplik uyarisi bos ciktiyla sahte PASS uretmesin.
    $out = @(cmd /c "git -c safe.directory=* -c core.safecrlf=false diff -- src/engine src/ui etodpx.conf src/Config.cs src/Program.cs 2>nul")
    if ($LASTEXITCODE -ne 0) { throw "git diff çalıştırılamadı (çıkış kodu $LASTEXITCODE); korunan dosyalar doğrulanamadı." }
    if ($out.Count -eq 0) { return '' }
    return ($out -join "`n").Trim()
}

function Test-IsEtodpxNrptSubKey($RegKeyItem) {
    if ($null -eq $RegKeyItem) { return $false }
    $name = [string]$RegKeyItem.PSChildName
    if ($name -ieq $EtodpxRuleGuid -or $name -ilike 'EtoDPX*') { return $true }
    try {
        $disp = [string]$RegKeyItem.GetValue('DisplayName', '')
        $comm = [string]$RegKeyItem.GetValue('Comment', '')
        if ($disp -ilike 'EtoDPX*' -or $comm -ilike 'etodpx-*') { return $true }
    } catch { }
    return $false
}

function Get-NrptSubKeyNames() {
    if (-not (Test-Path -LiteralPath $NrptRegPath)) { return @() }
    return @(Get-ChildItem -LiteralPath $NrptRegPath -ErrorAction SilentlyContinue |
             Select-Object -ExpandProperty PSChildName | Sort-Object)
}

function Get-EtodpxNrptSubKeys() {
    if (-not (Test-Path -LiteralPath $NrptRegPath)) { return @() }
    return @(Get-ChildItem -LiteralPath $NrptRegPath -ErrorAction SilentlyContinue |
             Where-Object { Test-IsEtodpxNrptSubKey $_ })
}

function Test-EffectiveRootLoopbackNrpt() {
    $policies = @(Get-DnsClientNrptPolicy -Effective -ErrorAction SilentlyContinue)
    foreach ($p in $policies) {
        $ns = @($p.Namespace)
        $servers = @($p.NameServers) + @($p.GenericDNSServers)
        if (($ns -contains '.') -and ($servers -contains '127.0.0.1')) {
            return $true
        }
    }
    return $false
}

# Ilke tablosu kayit defteri bildirimiyle eszamansiz guncellenir; tek anlik okuma yerine sinirli bekle.
function Wait-EffectiveRootLoopbackNrpt([bool]$Expected, [int]$TimeoutMs = 4000) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        if ((Test-EffectiveRootLoopbackNrpt) -eq $Expected) { return $true }
        if ($sw.ElapsedMilliseconds -ge $TimeoutMs) { return $false }
        Start-Sleep -Milliseconds 40
    }
}

function Get-NrptValueSnapshotText() {
    if (-not (Test-Path -LiteralPath $NrptRegPath)) { return '' }
    $rows = foreach ($k in @(Get-ChildItem -LiteralPath $NrptRegPath -ErrorAction SilentlyContinue | Sort-Object PSChildName)) {
        foreach ($v in @($k.GetValueNames() | Sort-Object)) {
            "{0}|{1}|{2}" -f $k.PSChildName, $v, (@($k.GetValue($v)) -join ',')
        }
    }
    return (@($rows) -join "`n")
}

# DnsQuery_W durum kodu: 0=kayit var, 9003=NXDOMAIN, 9501=NODATA.
# Yalnizca gecici hatalar (SERVFAIL, zaman asimi) yeniden denenir; 0/9003/9501 kesin yanittir.
function Get-SystemDnsStatus([string]$Domain, [bool]$Ipv6 = $false) {
    for ($i = 1; $i -le 3; $i++) {
        $code = [LiveWin32Dns]::QueryStatus($Domain, $Ipv6)
        if ($code -eq 0 -or $code -eq 9003 -or $code -eq 9501) { break }
        Start-Sleep -Milliseconds 300
    }
    return $code
}

# -Server parametresiz sistem cozumlemesi. Hata yoksa Ok=$true; NODATA yanitinda Addresses bostur.
function Resolve-SystemDns([string]$Name, [string]$Type) {
    $lastError = ''
    for ($i = 1; $i -le 3; $i++) {
        try {
            $ips = @(Resolve-DnsName -Name $Name -Type $Type -ErrorAction Stop |
                     Where-Object { $_.Type -eq $Type -and $_.IPAddress } |
                     ForEach-Object { [string]$_.IPAddress })
            return [pscustomobject]@{ Ok = $true; Addresses = $ips; Text = $(if ($ips.Count -gt 0) { $ips[0] } else { 'NODATA' }) }
        } catch {
            $lastError = $_.Exception.Message
            Start-Sleep -Milliseconds 300
        }
    }
    return [pscustomobject]@{ Ok = $false; Addresses = @(); Text = "HATA: $lastError" }
}

# Keep-alive kapali: acik kalsaydi sonraki kapilar Kapi 2'nin TCP baglantisini yeniden kullanir,
# yeni DNS sorgusu ve ClientHello olusmadigi icin kontrol hicbir sey kanitlamazdi.
function Test-HttpsHead([string]$Uri) {
    $lastError = ''
    for ($i = 1; $i -le 3; $i++) {
        try {
            $resp = Invoke-WebRequest -Uri $Uri -Method Head -UseBasicParsing -DisableKeepAlive -TimeoutSec 10
            if ([int]$resp.StatusCode -eq 200) {
                return [pscustomobject]@{ Ok = $true; Text = "HTTPS 200 OK (deneme $i)" }
            }
            $lastError = "HTTP $([int]$resp.StatusCode)"
        } catch {
            $lastError = $_.Exception.Message
        }
        Start-Sleep -Milliseconds 500
    }
    return [pscustomobject]@{ Ok = $false; Text = "HTTPS HATA: $lastError" }
}

# Ana surec ve --koruyucu bekcisi ayni exe adini tasir. Kalan surec sayisini dondurur.
function Wait-TerminalProcessesGone([int]$TimeoutMs = 5000) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        $left = @(Get-Process -Name 'etodpx-terminal' -ErrorAction SilentlyContinue).Count
        if ($left -eq 0 -or $sw.ElapsedMilliseconds -ge $TimeoutMs) { return $left }
        Start-Sleep -Milliseconds 100
    }
}

function Get-SessionStateText($Session) {
    $text = "DPI=$($Session.DpiState), AdBlocker=$($Session.AdBlockState)"
    if ($Session.LastError) { $text += ", SonHata=$($Session.LastError)" }
    return $text
}

function Get-WinDivertServiceState() {
    $svc = Get-Service -Name 'WinDivert' -ErrorAction SilentlyContinue
    if ($null -eq $svc) { return 'yok' }
    return [string]$svc.Status
}

function Get-AdapterDnsSnapshotText() {
    $rows = @(Get-DnsClientServerAddress -ErrorAction SilentlyContinue |
              Sort-Object InterfaceIndex, AddressFamily |
              ForEach-Object {
                  "{0}|{1}|{2}" -f $_.InterfaceIndex, $_.AddressFamily, (($_.ServerAddresses | Where-Object { $_ }) -join ',')
              })
    return ($rows -join "`n")
}

function Test-DomainsCoveredByListFile([string]$ListPath, [string[]]$Domains) {
    $ruleSet = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    foreach ($raw in [IO.File]::ReadLines($ListPath, [Text.Encoding]::UTF8)) {
        $t = $raw.Trim()
        if ($t.Length -eq 0 -or $t[0] -eq '#' -or $t[0] -eq ';' -or $t[0] -eq '!') { continue }
        if ($t.StartsWith('||')) { $t = $t.Substring(2) }
        if ($t.EndsWith('^')) { $t = $t.Substring(0, $t.Length - 1) }
        if ($t.StartsWith('*.')) { $t = $t.Substring(2) }
        $t = $t.Trim('.')
        if ($t.Length -gt 0) { [void]$ruleSet.Add($t) }
    }

    $missing = New-Object System.Collections.Generic.List[string]
    foreach ($d in $Domains) {
        $matched = $false
        $cur = $d.Trim('.').ToLowerInvariant()
        while ($true) {
            if ($ruleSet.Contains($cur)) {
                $matched = $true
                break
            }
            $dot = $cur.IndexOf('.')
            if ($dot -lt 0) { break }
            $cur = $cur.Substring($dot + 1)
        }
        if (-not $matched) { $missing.Add($d) }
    }
    return ,$missing.ToArray()
}

# Gomulu C# yardimcilari:
# 1) Win32 dnsapi.dll DnsQuery_W (dogrudan isletim sistemi Dnscache cozumleyicisi, -Server parametresiz)
# 2) Asenkron stdout/stderr okuyuculu canli etodpx-terminal.exe surucusu (kilitlenme olmadan 1/2/q durum gecisi)
Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

public static class LiveWin32Dns
{
    private const ushort DNS_TYPE_A = 1;
    private const ushort DNS_TYPE_AAAA = 28;
    private const uint DNS_QUERY_STANDARD = 0x00000000;

    [DllImport("dnsapi.dll", EntryPoint = "DnsQuery_W", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DnsQuery_W(
        string pszName,
        ushort wType,
        uint Options,
        IntPtr pExtra,
        out IntPtr ppQueryResults,
        IntPtr pReserved);

    [DllImport("dnsapi.dll", EntryPoint = "DnsRecordListFree", ExactSpelling = true)]
    private static extern void DnsRecordListFree(IntPtr pRecordList, int FreeType);

    public static int QueryStatus(string domain, bool ipv6)
    {
        IntPtr records = IntPtr.Zero;
        try
        {
            return DnsQuery_W(domain, ipv6 ? DNS_TYPE_AAAA : DNS_TYPE_A, DNS_QUERY_STANDARD, IntPtr.Zero, out records, IntPtr.Zero);
        }
        finally
        {
            if (records != IntPtr.Zero)
                DnsRecordListFree(records, 1);
        }
    }

    // Dogrudan 127.0.0.1:53 DnsSink UDP soketine RFC 1035 Type A sorgusu gonderip RCODE (0=NOERROR, 3=NXDOMAIN) dondurur.
    public static int QueryDirectLoopbackUdp(string domain, int port, out int answerCount)
    {
        answerCount = 0;
        var packet = new List<byte>(64);
        ushort txid = (ushort)(0x4500 ^ (Environment.TickCount & 0x0FFF));
        packet.Add((byte)(txid >> 8));
        packet.Add((byte)(txid & 0xFF));
        packet.Add(0x01); // RD=1
        packet.Add(0x00);
        packet.Add(0x00); packet.Add(0x01); // QDCOUNT=1
        packet.Add(0x00); packet.Add(0x00); // ANCOUNT=0
        packet.Add(0x00); packet.Add(0x00); // NSCOUNT=0
        packet.Add(0x00); packet.Add(0x00); // ARCOUNT=0

        string[] labels = domain.Trim('.').Split('.');
        for (int i = 0; i < labels.Length; i++)
        {
            byte[] lb = Encoding.ASCII.GetBytes(labels[i]);
            packet.Add((byte)lb.Length);
            packet.AddRange(lb);
        }
        packet.Add(0x00);
        packet.Add(0x00); packet.Add(0x01); // QTYPE=A
        packet.Add(0x00); packet.Add(0x01); // QCLASS=IN

        byte[] req = packet.ToArray();
        using (var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
        {
            sock.ReceiveTimeout = 2500;
            sock.SendTimeout = 2500;
            EndPoint ep = new IPEndPoint(IPAddress.Loopback, port);
            sock.SendTo(req, 0, req.Length, SocketFlags.None, ep);

            byte[] resp = new byte[2048];
            EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
            int n = sock.ReceiveFrom(resp, 0, resp.Length, SocketFlags.None, ref remote);
            if (n < 12) return -2;
            ushort rxId = (ushort)((resp[0] << 8) | resp[1]);
            if (rxId != txid || (resp[2] & 0x80) == 0) return -3;
            answerCount = (resp[6] << 8) | resp[7];
            return resp[3] & 0x0F;
        }
    }
}

public sealed class LiveTerminalSession : IDisposable
{
    private readonly Process _proc;
    private readonly object _sync = new object();
    private readonly List<string> _lines = new List<string>();
    private string _pendingDpi = "";
    private string _pendingAd = "";
    private string _dpiState = "";
    private string _adState = "";
    private string _lastError = "";
    private int _renderCount;

    public LiveTerminalSession(string exePath, string arguments, string workingDir)
    {
        var psi = new ProcessStartInfo(exePath, arguments ?? "")
        {
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        _proc = new Process { StartInfo = psi };
        _proc.OutputDataReceived += OnOutputLine;
        _proc.ErrorDataReceived += OnErrorLine;
        if (!_proc.Start())
            throw new InvalidOperationException("etodpx-terminal.exe baslatilamadi.");

        _proc.BeginOutputReadLine();
        _proc.BeginErrorReadLine();
    }

    public int ProcessId { get { return _proc.Id; } }
    public bool HasExited { get { return _proc.HasExited; } }
    public int ExitCode { get { return _proc.ExitCode; } }

    public string DpiState { get { lock (_sync) return _dpiState; } }
    public string AdBlockState { get { lock (_sync) return _adState; } }
    public string LastError { get { lock (_sync) return _lastError; } }
    public int RenderCount { get { lock (_sync) return _renderCount; } }

    private void OnOutputLine(object sender, DataReceivedEventArgs e)
    {
        if (e.Data == null) return;
        string line = e.Data.Trim();
        string stripped = line.StartsWith("\u2502", StringComparison.Ordinal) ? line.Substring(1).Trim() : line;
        lock (_sync)
        {
            _lines.Add(line);
            if (stripped.StartsWith("1   DPI", StringComparison.Ordinal))
            {
                if (stripped.IndexOf("KAPALI", StringComparison.Ordinal) >= 0) _pendingDpi = "KAPALI";
                else if (stripped.IndexOf("AÇIK", StringComparison.Ordinal) >= 0) _pendingDpi = "AÇIK";
            }
            else if (stripped.StartsWith("2   DNS AdBlocker", StringComparison.Ordinal))
            {
                if (stripped.IndexOf("KAPALI", StringComparison.Ordinal) >= 0) _pendingAd = "KAPALI";
                else if (stripped.IndexOf("AÇIK", StringComparison.Ordinal) >= 0) _pendingAd = "AÇIK";
            }
            else if ((stripped.StartsWith("1 Aç/Kapat", StringComparison.Ordinal) &&
                      stripped.IndexOf("Q Çıkış", StringComparison.Ordinal) >= 0) ||
                     line.StartsWith("Q - ", StringComparison.Ordinal))
            {
                _dpiState = _pendingDpi;
                _adState = _pendingAd;
                _renderCount++;
            }
            else if (line.StartsWith("DPI       :", StringComparison.Ordinal))
            {
                _pendingDpi = line.Substring("DPI       :".Length).Trim();
            }
            else if (line.StartsWith("AdBlocker :", StringComparison.Ordinal))
            {
                _pendingAd = line.Substring("AdBlocker :".Length).Trim();
            }
            else if (stripped.StartsWith("Hata:", StringComparison.Ordinal) ||
                     stripped.StartsWith("DNS geri alınamadı:", StringComparison.Ordinal))
            {
                _lastError = stripped;
            }
        }
    }

    private void OnErrorLine(object sender, DataReceivedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Data)) return;
        lock (_sync)
        {
            _lastError = e.Data.Trim();
            _lines.Add("[ERR] " + _lastError);
        }
    }

    public bool WaitInitialRender(int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (_proc.HasExited) return false;
            if (RenderCount >= 1) return true;
            Thread.Sleep(25);
        }
        return false;
    }

    public bool SendKeyAndWaitRender(string key, int timeoutMs)
    {
        int before = RenderCount;
        _proc.StandardInput.WriteLine(key);
        _proc.StandardInput.Flush();

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (_proc.HasExited) return key.Equals("q", StringComparison.OrdinalIgnoreCase);
            if (RenderCount > before)
            {
                Thread.Sleep(60); // Sonrasinda basilan olasi Hata/bildirim satiri icin kisa pencere
                return true;
            }
            Thread.Sleep(25);
        }
        return false;
    }

    public double WorkingSetMiB()
    {
        _proc.Refresh();
        return _proc.WorkingSet64 / (1024.0 * 1024.0);
    }

    public double PrivateMemoryMiB()
    {
        _proc.Refresh();
        return _proc.PrivateMemorySize64 / (1024.0 * 1024.0);
    }

    public bool QuitCleanly(int timeoutMs)
    {
        if (_proc.HasExited) return _proc.ExitCode == 0;
        try
        {
            _proc.StandardInput.WriteLine("q");
            _proc.StandardInput.Flush();
            _proc.StandardInput.Close();
        }
        catch { }
        return _proc.WaitForExit(timeoutMs) && _proc.ExitCode == 0;
    }

    public string GetTranscript()
    {
        lock (_sync)
        {
            return string.Join(Environment.NewLine, _lines.ToArray());
        }
    }

    public void Dispose()
    {
        try
        {
            if (!_proc.HasExited)
            {
                try { QuitCleanly(1500); } catch { }
                if (!_proc.HasExited)
                {
                    try { _proc.Kill(); } catch { }
                    _proc.WaitForExit(1000);
                }
            }
        }
        catch { }
        finally
        {
            _proc.Dispose();
        }
    }
}
"@

Write-Host ""
Write-Host "========================================================================"
Write-Host " EtoDPX Next — Faz 3 Ön-Uçuş ve Sigortalı Canlı Windows 11 Kabul Testi"
Write-Host "========================================================================"

$IsAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
Write-Host ("  Oturum Yönetici Yetkisi (Administrator) : {0}" -f $IsAdmin)

# ==============================================================================
# ÖN-UÇUŞ (SALT OKUNUR KOD VE DEPO HİJYENİ KONTROLLERİ)
# ==============================================================================
Write-Host "`n--- ÖN-UÇUŞ: Salt Okunur Kod ve MIT/GPL-3.0 Depo Hijyeni ---"

$dnsLoopHits = @(Select-String -Path 'src\adblock\DnsUpstream.cs', 'src\adblock\DnsSink.cs' `
    -Pattern 'Dns\.GetHost|HttpWebRequest|WebClient|HttpClient' -ErrorAction SilentlyContinue)
Add-GateResult 'ÖN-UÇUŞ' 'Özyineleme (DNS Loop) Kontrolü' ($(if ($dnsLoopHits.Count -eq 0) { 'PASS' } else { 'FAIL' })) `
    "DnsUpstream.cs ve DnsSink.cs içinde sistem DNS çözümleyicisi çağrısı = $($dnsLoopHits.Count)"

$sharedLockHits = @(Select-String -Path 'src\adblock\DnsSink.cs' -Pattern '_updateLock|StateLock' -ErrorAction SilentlyContinue)
$preMutexUpdate = (Get-Content 'src\terminal\Terminal.cs' -Raw) -match 'if \(updateOnly\)[\s\S]+?Global\\etodpx-single-instance'
Add-GateResult 'ÖN-UÇUŞ' 'Güncelleme Kilit Yalıtımı' ($(if ($sharedLockHits.Count -eq 0 -and $preMutexUpdate) { 'PASS' } else { 'FAIL' })) `
    'DnsSink kural okuması Interlocked (kilitsiz); --guncelle tek-örnek kilidinden ve DnsSink sorgu yolundan bağımsız'

$gitignoreRaw = Get-Content '.gitignore' -Raw
$hygieneOk = ($gitignoreRaw -match '(?m)^bin/\s*$') -and
             ($gitignoreRaw -match 'adblock\.lastgood\.txt') -and
             ($gitignoreRaw -match 'adblock-meta\.conf') -and
             ($gitignoreRaw -match 'etodpx-adblock-journal\.conf')
Add-GateResult 'ÖN-UÇUŞ' 'MIT vs GPL-3.0 Depo Hijyeni' ($(if ($hygieneOk) { 'PASS' } else { 'FAIL' })) `
    'İndirilen GPL-3.0 liste bin\ altında tutuluyor ve çalışma zamanı liste/günlük dosyaları .gitignore korumalı'

$protDiff = Get-ProtectedFilesGitDiff
Add-GateResult 'ÖN-UÇUŞ' 'Korunan Dosya Bütünlüğü' ($(if ($protDiff.Length -eq 0) { 'PASS' } else { 'FAIL' })) `
    "src/engine, src/ui, etodpx.conf, Config.cs, Program.cs git diff = $($protDiff.Length) bayt"

if (-not (Test-Path -LiteralPath $TerminalExe)) {
    cmd /c "build-terminal.cmd" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "build-terminal.cmd başarısız oldu." }
}

$preRunning = @(Get-Process -Name 'etodpx', 'etodpx-terminal' -ErrorAction SilentlyContinue)
if ($preRunning.Count -gt 0) {
    Add-GateResult 'ÖN-UÇUŞ' 'Çalışan Süreç Kontrolü' 'FAIL' `
        ("Test öncesi açık EtoDPX süreci bulundu (PID: {0}). Lütfen önce kapatın." -f (($preRunning | Select-Object -ExpandProperty Id) -join ', '))
}

# ==============================================================================
# KAPI 1 (Yönetici Olmadan da Çalışabilen Canlı HTTPS HaGeZi Multi PRO İndirme)
# ==============================================================================
Write-Host "`n--- KAPI 1: Canlı HaGeZi Multi PRO (~240k+) HTTPS İndirme ve Depo Koruması ---"

$rootStarterHashBefore = Get-FileSha256 $RootStarterList
$rootStarterRuleCount = @(Get-Content $RootStarterList -Encoding UTF8 |
    Where-Object { $_.Trim().Length -gt 0 -and -not $_.Trim().StartsWith('#') }).Count

$swDownload = [Diagnostics.Stopwatch]::StartNew()
# PS 5.1: EAP=Stop iken 2>&1 ilk stderr satirinda firlatir ve cikis kodu hic okunmaz.
$ErrorActionPreference = 'Continue'
$updateOut = & $TerminalExe '--guncelle' 2>&1 | Out-String
$updateExit = $LASTEXITCODE
$ErrorActionPreference = 'Stop'
$swDownload.Stop()

if ($updateExit -ne 0) {
    Add-GateResult 'KAPI 1' 'Canlı HTTPS --guncelle İndirmesi' 'FAIL' "Çıkış kodu $updateExit : $($updateOut.Trim())"
}

$binListPath = Join-Path $BinDir 'adblock.txt'
$binMetaPath = Join-Path $BinDir 'adblock-meta.conf'
$binListBytes = (Get-Item -LiteralPath $binListPath).Length
$metaLines = Get-Content -LiteralPath $binMetaPath -Encoding UTF8
$metaMap = @{}
foreach ($ml in $metaLines) {
    $eq = $ml.IndexOf('=')
    if ($eq -gt 0 -and -not $ml.StartsWith('#')) {
        $metaMap[$ml.Substring(0, $eq).Trim()] = $ml.Substring($eq + 1).Trim()
    }
}
$downloadedRules = [int]($metaMap['block_count'])
$rootStarterHashAfter = Get-FileSha256 $RootStarterList

$script:Metrics['HaGeZiRules'] = $downloadedRules
$script:Metrics['HaGeZiBytes'] = $binListBytes
$script:Metrics['HaGeZiDownloadMs'] = [int]$swDownload.ElapsedMilliseconds
$script:Metrics['HaGeZiSource'] = $metaMap['source_url']
$script:Metrics['HaGeZiVersion'] = $metaMap['source_version']
$script:Metrics['HaGeZiLicense'] = $metaMap['source_license']
$script:Metrics['HaGeZiSha256'] = $metaMap['sha256']

Add-GateResult 'KAPI 1' 'Canlı HTTPS HaGeZi Multi PRO İndirme' `
    ($(if ($downloadedRules -gt 180000 -and $binListBytes -gt 3000000 -and $metaMap['source_url'] -match 'pro-onlydomains\.txt$') { 'PASS' } else { 'FAIL' })) `
    ("$downloadedRules kural ($([math]::Round($binListBytes / 1MB, 2)) MiB) $($swDownload.ElapsedMilliseconds) ms içinde indirildi")

Add-GateResult 'KAPI 1' 'adblock-meta.conf Kayıt Doğrulaması' `
    ($(if ($metaMap['source_url'] -match '^https://' -and $metaMap['sha256'].Length -eq 64 -and $metaMap['updated_utc']) { 'PASS' } else { 'FAIL' })) `
    ("Kaynak=$($metaMap['source_url']) | Sürüm=$($metaMap['source_version']) | Lisans=$($metaMap['source_license'])")

Add-GateResult 'KAPI 1' 'Depo Kökü 24 Kurallık MIT adblock.txt Koruması' `
    ($(if ($rootStarterHashBefore -eq $rootStarterHashAfter -and $rootStarterRuleCount -eq 24) { 'PASS' } else { 'FAIL' })) `
    ("Kök adblock.txt değişmedi ($rootStarterRuleCount kural, SHA-256=$($rootStarterHashAfter.Substring(0,16))...)")

$missingBlockedDomains = Test-DomainsCoveredByListFile $binListPath $BlockedTestDomains
Add-GateResult 'KAPI 1' 'Canlı Test Reklam Alan Adları HaGeZi Kapsam Doğrulaması' `
    ($(if ($missingBlockedDomains.Count -eq 0) { 'PASS' } else { 'FAIL' })) `
    ("bin\adblock.txt içinde doğrulandı: $($BlockedTestDomains -join ', ')")

# ==============================================================================
# YÖNETİCİ YETKİSİ YOKSA: İZOLE HAGEZI PRO BELLEK ÖN ÖLÇÜMÜ + ELEVATION_REQUIRED ÇIKIŞI
# ==============================================================================
if (-not $IsAdmin) {
    Write-Host "`n--- YÖNETİCİ YETKİSİ GEREKLİ (ELEVATION_REQUIRED) ---" -ForegroundColor Yellow

    # İzole kipte gerçek HaGeZi Multi PRO listesiyle bellek ön-ölçümünü yine de kaydet.
    $isoSession = New-Object LiveTerminalSession($TerminalExe, '--izole', $BinDir)
    try {
        [void]$isoSession.WaitInitialRender(5000)
        [void]$isoSession.SendKeyAndWaitRender('2', 10000)
        Start-Sleep -Milliseconds 500
        $isoWs = [math]::Round($isoSession.WorkingSetMiB(), 2)
        $isoPriv = [math]::Round($isoSession.PrivateMemoryMiB(), 2)
        $script:Metrics['IsolatedProWsMiB'] = $isoWs
        $script:Metrics['IsolatedProPrivMiB'] = $isoPriv
        Add-GateResult 'KAPI 1' 'Gerçek HaGeZi Multi PRO İzole Bellek Ön-Ölçümü' 'PASS' `
            ("WorkingSet = $isoWs MiB | PrivateMemory = $isoPriv MiB ($downloadedRules aktif kural)")
    } finally {
        $isoSession.Dispose()
    }

    Add-GateResult 'KAPI 0' '90 Saniyelik Ölü Adam Sigortası ve Canlı HKLM Anlık Görüntüsü' 'ELEVATION_REQUIRED' `
        'HKLM NRPT yazma/silme sigortası için Yönetici (Administrator) PowerShell oturumu gerekiyor'
    Add-GateResult 'KAPI 2' 'Canlı Windows 11 Dnscache Etkin NRPT ve Sistem DNS Çözümlemesi' 'ELEVATION_REQUIRED' `
        'UAC sınırlaması: HKLM\...\DnsPolicyConfig ve port 53 bağlama Yönetici yetkisi gerektirir'
    Add-GateResult 'KAPI 3' 'Canlı HKLM Üzerinde Gerçek taskkill /F Çökme Kurtarması' 'ELEVATION_REQUIRED' `
        'Canlı HKLM NRPT üzerinde taskkill /F bekçi testi Yönetici yetkisi gerektirir'
    Add-GateResult 'KAPI 4' 'Canlı 4''lü Durum Matrisi (DPI x AdBlocker: 00, 10, 01, 11)' 'ELEVATION_REQUIRED' `
        'WinDivert çekirdek sürücüsü ve canlı NRPT birlikte testi Yönetici yetkisi gerektirir'
    Add-GateResult 'KAPI 5' 'Canlı Temiz Kapanış ve HKLM Bitiş Bütünlüğü' 'ELEVATION_REQUIRED' `
        'Canlı kabul kapıları Yönetici PowerShell penceresinde çalıştırılmayı bekliyor'

    $elevCmd = 'powershell -NoProfile -ExecutionPolicy Bypass -File "{0}"' -f $PSCommandPath
    $reportLines = @(
        '# EtoDPX Next — Faz 3 Canlı Windows 11 Kabul Testi Raporu',
        '',
        ("**Tarih:** {0}  " -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz')),
        '**Genel Durum:** `ELEVATION_REQUIRED` *(Ön-Uçuş ve Kapı 1 canlı HTTPS HaGeZi indirmesi `PASS`; Kapı 0 ve Kapı 2–5 Yönetici PowerShell onayı bekliyor)*',
        '',
        '## 1. Yönetici PowerShell Komutu',
        '',
        'Mevcut ajan/terminal oturumu standart kullanıcı (`IsAdministrator = False`) yetkisinde çalıştığı için `HKLM\...\DnsPolicyConfig` ve `WinDivert` çekirdek sürücüsü erişimi UAC tarafından kısıtlıdır. 90 saniyelik otomatik geri alma sigortalı canlı kabul testinin tamamını çalıştırmak için **Yönetici (Administrator) PowerShell** penceresinde şu tek satırlık komutu çalıştırın:',
        '',
        '```powershell',
        $elevCmd,
        '```',
        '',
        '## 2. Tamamlanan Ön-Uçuş ve Kapı 1 Sonuçları',
        '',
        '| Kapı | Kontrol | Durum | Ayrıntı |',
        '|---|---|---|---|'
    )
    foreach ($r in $script:Results) {
        $reportLines += ('| **{0}** | {1} | `{2}` | {3} |' -f $r.Gate, $r.Check, $r.Status, ($r.Detail -replace '\|', '/'))
    }
    # Standart kullanici on-ucusu, onceki canli PASS raporunun uzerine yazmamali.
    $hasLivePass = (Test-Path -LiteralPath $ReportPath) -and
        [IO.File]::ReadAllText($ReportPath, [Text.Encoding]::UTF8).Contains('**Genel Durum:** `PASS`')
    Write-Host ""
    if ($hasLivePass) {
        Write-Host "  Canlı PASS raporu korundu: $ReportPath" -ForegroundColor Cyan
    } else {
        [IO.File]::WriteAllLines($ReportPath, $reportLines, (New-Object System.Text.UTF8Encoding($true)))
        Write-Host "  Rapor yazıldı: $ReportPath" -ForegroundColor Cyan
    }
    Write-Host "  Yönetici PowerShell komutu:" -ForegroundColor Yellow
    Write-Host "    $elevCmd" -ForegroundColor White
    Write-Host ""
    if ($AllowNonAdminPreFlight) { exit 0 } else { exit 10 }
}

# ==============================================================================
# KAPI 0: BAŞLANGIÇ ANLIK GÖRÜNTÜSÜ VE 90 SANİYELİK ÖLÜ ADAM SİGORTASI
# ==============================================================================
Write-Host "`n--- KAPI 0: Başlangıç Anlık Görüntüsü ve 90 Saniyelik Ölü Adam Sigortası ---"

$baselineSubKeys = @(Get-NrptSubKeyNames)
$baselineEffective = @(Get-DnsClientNrptPolicy -Effective -ErrorAction SilentlyContinue)
$baselineWinDivert = Get-WinDivertServiceState
$baselineAdapterDns = Get-AdapterDnsSnapshotText
$baselineHostsHash = Get-FileSha256 $HostsFilePath

if (@(Get-EtodpxNrptSubKeys).Count -gt 0) {
    & $TerminalExe '--geri-al' | Out-Null
    if (@(Get-EtodpxNrptSubKeys).Count -gt 0) {
        Add-GateResult 'KAPI 0' 'Önceki Oturum Kalıntısı Temizliği' 'FAIL' '--geri-al sonrası EtoDPX NRPT anahtarı hâlâ duruyor'
    }
    $baselineSubKeys = @(Get-NrptSubKeyNames)
    $baselineEffective = @(Get-DnsClientNrptPolicy -Effective -ErrorAction SilentlyContinue)
}
$baselineNrptValues = Get-NrptValueSnapshotText

$disarmFile = Join-Path $env:TEMP ("etodpx-deadman-disarm-" + [guid]::NewGuid().ToString('N') + ".flag")
$leaseFile = Join-Path $env:TEMP ("etodpx-deadman-lease-" + [guid]::NewGuid().ToString('N') + ".flag")
$watchdogScriptPath = Join-Path $env:TEMP ("etodpx-deadman-watchdog-" + [guid]::NewGuid().ToString('N') + ".ps1")
$deadmanLogPath = Join-Path $BinDir 'etodpx-deadman.log'

$watchdogCode = @"
`$ErrorActionPreference = 'SilentlyContinue'
`$disarm = '$($disarmFile.Replace("'", "''"))'
`$lease = '$($leaseFile.Replace("'", "''"))'
`$regPath = '$NrptRegPath'
`$ruleGuid = '$EtodpxRuleGuid'
`$logPath = '$($deadmanLogPath.Replace("'", "''"))'

`$last = [DateTime]::UtcNow
while ((([DateTime]::UtcNow) - `$last).TotalSeconds -lt 90) {
    if (Test-Path -LiteralPath `$disarm) {
        Remove-Item -LiteralPath `$disarm -Force -ErrorAction SilentlyContinue
        exit 0
    }
    if (Test-Path -LiteralPath `$lease) {
        `$w = [IO.File]::GetLastWriteTimeUtc(`$lease)
        if (`$w -gt `$last) { `$last = `$w }
    }
    Start-Sleep -Milliseconds 500
}

# Son basarili kontrolden beri 90 saniye gecti ve iptal bayragi yok: acil geri alma!
Get-Process -Name 'etodpx-terminal' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
if (Test-Path -LiteralPath `$regPath) {
    Get-ChildItem -LiteralPath `$regPath -ErrorAction SilentlyContinue | ForEach-Object {
        `$n = [string]`$_.PSChildName
        `$d = [string]`$_.GetValue('DisplayName', '')
        `$c = [string]`$_.GetValue('Comment', '')
        if (`$n -ieq `$ruleGuid -or `$n -ilike 'EtoDPX*' -or `$d -ilike 'EtoDPX*' -or `$c -ilike 'etodpx-*') {
            Remove-Item -LiteralPath `$_.PSPath -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}
Clear-DnsClientCache -ErrorAction SilentlyContinue
"[`$(Get-Date -Format o)] 90sn olu adam sigortasi tetiklendi ve EtoDPX NRPT kurallari temizlendi." | Out-File -FilePath `$logPath -Append -Encoding utf8
"@

[IO.File]::WriteAllText($watchdogScriptPath, $watchdogCode, (New-Object System.Text.UTF8Encoding($true)))
$watchdogProc = Start-Process -FilePath "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" `
    -ArgumentList @('-NoLogo', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', ('"{0}"' -f $watchdogScriptPath)) `
    -WindowStyle Hidden -PassThru
Start-Sleep -Milliseconds 1000 # Acilista hemen dusen bir sigorta 'aktif' sayilmasin
$script:DeadmanLeaseFile = $leaseFile

Add-GateResult 'KAPI 0' 'Başlangıç HKLM NRPT ve Ağ Anlık Görüntüsü' 'PASS' `
    ("Mevcut NRPT alt anahtar sayısı = $($baselineSubKeys.Count) ($($baselineSubKeys -join ', ')); Etkin ilke = $($baselineEffective.Count)")
Add-GateResult 'KAPI 0' '90 Saniyelik Bağımsız Ölü Adam Sigortası' `
    ($(if ($null -ne $watchdogProc -and -not $watchdogProc.HasExited) { 'PASS' } else { 'FAIL' })) `
    ("Bağımsız sigorta süreci aktif (PID=$($watchdogProc.Id)); süre her başarılı kontrolde yenilenir")

$liveSession = $null
$cleanCompleted = $false
try {
    # ==========================================================================
    # KAPI 2: GERÇEK WINDOWS 11 DNSCACHE ETKİN NRPT VE SİSTEM DNS ÇÖZÜMLEMESİ
    # ==========================================================================
    Write-Host "`n--- KAPI 2: Gerçek Windows 11 Dnscache Etkin NRPT ve Sistem DNS Çözümlemesi ---"

    $liveSession = New-Object LiveTerminalSession($TerminalExe, '', $BinDir)
    if (-not $liveSession.WaitInitialRender(15000)) {
        Add-GateResult 'KAPI 2' 'Canlı Terminal Başlatma' 'FAIL' ("İlk ekran gelmedi: " + $liveSession.LastError)
    }

    $swEnable = [Diagnostics.Stopwatch]::StartNew()
    $toggledOn = $liveSession.SendKeyAndWaitRender('2', 20000)
    if (-not $toggledOn -or $liveSession.AdBlockState -ne 'AÇIK') {
        Add-GateResult 'KAPI 2' 'Canlı AdBlocker Açılışı (HaGeZi Multi PRO)' 'FAIL' `
            ("AdBlocker AÇIK durumuna geçemedi (Durum=$($liveSession.AdBlockState), Hata=$($liveSession.LastError))")
    }

    # Kendi suresiyle bekler: acilis yavas kalsa da (ilk Defender taramasi) tablo mutlaka okunur.
    $effectiveDetected = Wait-EffectiveRootLoopbackNrpt $true
    $swEnable.Stop()
    $script:Metrics['EffectiveDetectMs'] = [int]$swEnable.ElapsedMilliseconds

    $ownedNow = @(Get-EtodpxNrptSubKeys)
    Add-GateResult 'KAPI 2' 'Windows 11 Dnscache Get-DnsClientNrptPolicy -Effective Algılaması' `
        ($(if ($effectiveDetected -and $ownedNow.Count -eq 1) { 'PASS' } else { 'FAIL' })) `
        ("'.' -> 127.0.0.1 etkin=$effectiveDetected (Algılama=$($swEnable.ElapsedMilliseconds) ms, Anahtar=$(($ownedNow | ForEach-Object { $_.PSChildName }) -join ', '))")

    # a0) Once dogrudan 127.0.0.1:53 DnsSink UDP soketinin yanitini dogrula
    $ansBlocked0 = 0
    $ansBlocked1 = 0
    $ansAllowed = 0
    $directBlocked0 = [LiveWin32Dns]::QueryDirectLoopbackUdp($BlockedTestDomains[0], 53, [ref]$ansBlocked0)
    $directBlocked1 = [LiveWin32Dns]::QueryDirectLoopbackUdp($BlockedTestDomains[1], 53, [ref]$ansBlocked1)
    $directAllowed = -1
    for ($i = 1; $i -le 3 -and -not ($directAllowed -eq 0 -and $ansAllowed -gt 0); $i++) {
        # Ust sunucunun tek seferlik SERVFAIL/zaman asimi yaniti sahte FAIL uretmesin.
        try { $directAllowed = [LiveWin32Dns]::QueryDirectLoopbackUdp('github.com', 53, [ref]$ansAllowed) } catch { $directAllowed = -1 }
    }
    Add-GateResult 'KAPI 2' 'Doğrudan 127.0.0.1:53 DnsSink Soket Doğrulaması' `
        ($(if ($directBlocked0 -eq 3 -and $directBlocked1 -eq 3 -and $directAllowed -eq 0 -and $ansAllowed -gt 0) { 'PASS' } else { 'FAIL' })) `
        ("$($BlockedTestDomains[0]) RCODE=$directBlocked0, $($BlockedTestDomains[1]) RCODE=$directBlocked1 (3=NXDOMAIN), github.com RCODE=$directAllowed (ANCOUNT=$ansAllowed)")

    Clear-DnsClientCache

    # a) Engelli reklam alan adlari (-Server 127.0.0.1 VERMEDEN dogrudan sistem Dnscache uzerinden!)
    foreach ($blockedHost in $BlockedTestDomains) {
        $win32Code = Get-SystemDnsStatus $blockedHost
        $psBlocked = $false
        $psResolvedDetail = ''
        try {
            $psRecords = @(Resolve-DnsName -Name $blockedHost -Type A -ErrorAction Stop | Where-Object { $_.IPAddress })
            $psResolvedDetail = " [Resolve-DnsName IP: $(($psRecords | Select-Object -ExpandProperty IPAddress) -join ',')]"
        } catch {
            $psBlocked = $true
        }
        $dotnetBlocked = $false
        $dotnetResolvedDetail = ''
        try {
            $dnIps = @([System.Net.Dns]::GetHostAddresses($blockedHost))
            $dotnetResolvedDetail = " [Dns.GetHostAddresses IP: $(($dnIps | ForEach-Object { $_.IPAddressToString }) -join ',')]"
        } catch {
            $dotnetBlocked = $true
        }

        Add-GateResult 'KAPI 2' ("Sistem Düzeyi Engelleme ($blockedHost)") `
            ($(if ($win32Code -eq 9003 -and $psBlocked -and $dotnetBlocked) { 'PASS' } else { 'FAIL' })) `
            ("DnsQuery_W=$win32Code (9003=NXDOMAIN), Resolve-DnsName engellendi=$psBlocked$psResolvedDetail, Dns.GetHostAddresses engellendi=$dotnetBlocked$dotnetResolvedDetail")
    }

    # b) Izinli gercek alan adlari (-Server parametresiz!). Cift yigin kaniti gercekten AAAA yayinlayan iki
    #    bagimsiz alan adiyla alinir; github.com genel DNS'te AAAA yayinlamaz, orada beklenen yanit temiz NODATA'dir.
    foreach ($dualHost in @('cloudflare.com', 'google.com')) {
        $dualA = Resolve-SystemDns $dualHost 'A'
        $dualAAAA = Resolve-SystemDns $dualHost 'AAAA'
        Add-GateResult 'KAPI 2' "Sistem Düzeyi İzinli A + AAAA Çözümlemesi ($dualHost)" `
            ($(if ($dualA.Addresses.Count -gt 0 -and $dualAAAA.Addresses.Count -gt 0) { 'PASS' } else { 'FAIL' })) `
            ("A=$($dualA.Text), AAAA=$($dualAAAA.Text)")
    }

    $ghA = Resolve-SystemDns 'github.com' 'A'
    $ghAAAA = Resolve-SystemDns 'github.com' 'AAAA'
    $ghAAAACode = Get-SystemDnsStatus 'github.com' $true
    $ghDotnet = try { @([System.Net.Dns]::GetHostAddresses('github.com')).Count } catch { 0 }
    Add-GateResult 'KAPI 2' 'Yalnızca IPv4 Alan Adı: A Kaydı + Temiz AAAA NODATA (github.com)' `
        ($(if ($ghA.Addresses.Count -gt 0 -and $ghDotnet -gt 0 -and $ghAAAA.Ok -and $ghAAAA.Addresses.Count -eq 0 -and $ghAAAACode -eq 9501) { 'PASS' } else { 'FAIL' })) `
        ("A=$($ghA.Text), AAAA=$($ghAAAA.Text), DnsQuery_W(AAAA)=$ghAAAACode (9501=NODATA), Dns.GetHostAddresses adres sayısı=$ghDotnet")

    $https2 = Test-HttpsHead 'https://github.com'
    Add-GateResult 'KAPI 2' 'Canlı HTTPS Bağlantısı (https://github.com)' $(if ($https2.Ok) { 'PASS' } else { 'FAIL' }) $https2.Text

    # c) Gercek HaGeZi Multi PRO listesi yukluyken canli bellek olcumu
    Start-Sleep -Milliseconds 300
    $liveWs = [math]::Round($liveSession.WorkingSetMiB(), 2)
    $livePriv = [math]::Round($liveSession.PrivateMemoryMiB(), 2)
    $script:Metrics['LiveProWsMiB'] = $liveWs
    $script:Metrics['LiveProPrivMiB'] = $livePriv
    Add-GateResult 'KAPI 2' 'Canlı Süreç Bellek Ölçümü (HaGeZi Multi PRO)' 'PASS' `
        ("WorkingSet64 = $liveWs MiB | PrivateMemorySize64 = $livePriv MiB (PID=$($liveSession.ProcessId))")

    # ==========================================================================
    # KAPI 3: CANLI HKLM ÜZERİNDE GERÇEK taskkill /F ÇÖKME KURTARMASI
    # ==========================================================================
    Write-Host "`n--- KAPI 3: Canlı HKLM Üzerinde Gerçek taskkill /F Çökme Kurtarması ---"

    $victimPid = $liveSession.ProcessId
    if (@(Get-EtodpxNrptSubKeys).Count -ne 1 -or -not (Wait-EffectiveRootLoopbackNrpt $true)) {
        Add-GateResult 'KAPI 3' 'taskkill Öncesi Aktif HKLM NRPT Teyidi' 'FAIL' 'NRPT kuralı aktif değil'
    }

    # Bekci hic baslamadiysa veya erken ciktiysa kurtarma olcumune girmeden burada gorunsun.
    $guardianInfo = @(Get-CimInstance Win32_Process -Filter "ParentProcessId = $victimPid" -ErrorAction SilentlyContinue |
                      Where-Object { $_.CommandLine -like "*--koruyucu $victimPid *" })
    $guardian = $null
    if ($guardianInfo.Count -eq 1) {
        try {
            $guardian = [Diagnostics.Process]::GetProcessById([int]$guardianInfo[0].ProcessId)
            [void]$guardian.Handle
        } catch { $guardian = $null }
    }
    $guardianAlive = ($null -ne $guardian) -and (-not $guardian.HasExited)
    Add-GateResult 'KAPI 3' 'taskkill Öncesi Canlı --koruyucu Bekçisi' $(if ($guardianAlive) { 'PASS' } else { 'FAIL' }) `
        "Ana PID=$victimPid, bekçi sayısı=$($guardianInfo.Count), Guardian PID=$(($guardianInfo | ForEach-Object { $_.ProcessId }) -join ', '), canlı=$guardianAlive"

    # Kurtarma suresi kurbanin gercek cikis anindan olculur; taskkill.exe'nin kendi acilis suresi sayilmaz.
    # Handle'lar onceden acilir, yoksa PS 5.1'de ExitTime/ExitCode surec bittikten sonra okunamaz.
    $victim = [Diagnostics.Process]::GetProcessById($victimPid)
    [void]$victim.Handle
    $tkProc = Start-Process -FilePath "$env:SystemRoot\System32\taskkill.exe" -ArgumentList @('/F', '/PID', "$victimPid") `
        -WindowStyle Hidden -PassThru
    [void]$tkProc.Handle

    $keyCleared = $false
    $swKill = [Diagnostics.Stopwatch]::StartNew()
    while ($swKill.ElapsedMilliseconds -lt 10000) {
        if (@(Get-EtodpxNrptSubKeys).Count -eq 0) {
            $keyCleared = $true
            break
        }
        Start-Sleep -Milliseconds 5
    }
    $clearedAt = [DateTime]::Now

    $tkOk = $tkProc.WaitForExit(5000) -and $tkProc.ExitCode -eq 0
    $victimExited = $victim.WaitForExit(5000)
    $cleanupMs = -1
    if ($keyCleared -and $victimExited) {
        $cleanupMs = [int][math]::Max(0, ($clearedAt - $victim.ExitTime).TotalMilliseconds)
    }
    $script:Metrics['TaskkillRecoveryMs'] = $cleanupMs

    # Canli bekci taskkill sonrasinda da cokebilir (or. 0xE0434352 = islenmeyen .NET hatasi).
    $guardianExit = 'çıkmadı'
    if ($guardian.WaitForExit(5000)) { $guardianExit = '0x{0:X8}' -f $guardian.ExitCode }

    $liveSession.Dispose()
    $liveSession = $null

    $effectiveGone = Wait-EffectiveRootLoopbackNrpt $false
    Add-GateResult 'KAPI 3' 'taskkill /F Sonrası --koruyucu Canlı HKLM NRPT Temizliği' `
        ($(if ($tkOk -and $guardianExit -eq '0x00000000' -and $keyCleared -and $cleanupMs -ge 0 -and $cleanupMs -lt 1000 -and $effectiveGone) { 'PASS' } else { 'FAIL' })) `
        ("taskkill başarılı=$tkOk, HKLM NRPT anahtarı silindi=$keyCleared ($cleanupMs ms), bekçi çıkış kodu=$guardianExit, etkin tablodan kalktı=$effectiveGone")

    Clear-DnsClientCache
    $postKillDns = Resolve-SystemDns 'github.com' 'A'
    $postKillHttps = Test-HttpsHead 'https://github.com'
    Add-GateResult 'KAPI 3' 'taskkill /F Hemen Sonrası Normal Sistem DNS ve HTTPS' `
        ($(if ($postKillDns.Addresses.Count -gt 0 -and $postKillHttps.Ok) { 'PASS' } else { 'FAIL' })) `
        ("github.com -> $($postKillDns.Text) | $($postKillHttps.Text)")

    # Bekci anahtari sildikten sonra gunlugu de yazar; yeni oturum onunla yarismasin.
    $guardianLeft = Wait-TerminalProcessesGone
    Add-GateResult 'KAPI 3' 'Bekçi Sürecinin Kendiliğinden Kapanması' $(if ($guardianLeft -eq 0) { 'PASS' } else { 'FAIL' }) `
        "Kalan etodpx-terminal süreci = $guardianLeft"

    # ==========================================================================
    # KAPI 4: 4'LÜ DURUM MATRİSİ (DPI x AdBlocker: 00, 10, 01, 11)
    # ==========================================================================
    Write-Host "`n--- KAPI 4: Canlı 4'lü Durum Matrisi (00 -> 10 -> 01 -> 11 -> Tekil Kapatma) ---"

    $liveSession = New-Object LiveTerminalSession($TerminalExe, '', $BinDir)
    if (-not $liveSession.WaitInitialRender(15000)) {
        Add-GateResult 'KAPI 4' 'Matris Oturumu Başlatma' 'FAIL' $liveSession.LastError
    }

    # 1) 00: DPI KAPALI / AdBlocker KAPALI
    $s00Ok = ($liveSession.DpiState -eq 'KAPALI') -and ($liveSession.AdBlockState -eq 'KAPALI') -and (Wait-EffectiveRootLoopbackNrpt $false)
    $r00 = Resolve-SystemDns 'github.com' 'A'
    Add-GateResult 'KAPI 4' 'Durum 00 (DPI KAPALI / AdBlocker KAPALI)' `
        ($(if ($s00Ok -and $r00.Addresses.Count -gt 0) { 'PASS' } else { 'FAIL' })) `
        ("$(Get-SessionStateText $liveSession), github.com=$($r00.Text)")

    # 2) 10: DPI AÇIK / AdBlocker KAPALI (ilk acilista WinDivert surucusu yuklenir)
    [void]$liveSession.SendKeyAndWaitRender('1', 20000)
    $s10Ok = ($liveSession.DpiState -eq 'AÇIK') -and ($liveSession.AdBlockState -eq 'KAPALI') -and (Wait-EffectiveRootLoopbackNrpt $false)
    Clear-DnsClientCache
    $r10 = Resolve-SystemDns 'github.com' 'A'
    $h10 = Test-HttpsHead 'https://github.com'
    Add-GateResult 'KAPI 4' 'Durum 10 (DPI AÇIK / AdBlocker KAPALI)' `
        ($(if ($s10Ok -and $r10.Addresses.Count -gt 0 -and $h10.Ok) { 'PASS' } else { 'FAIL' })) `
        ("$(Get-SessionStateText $liveSession), github.com=$($r10.Text), $($h10.Text)")

    # 3) 01: DPI KAPALI / AdBlocker AÇIK
    [void]$liveSession.SendKeyAndWaitRender('1', 20000)
    [void]$liveSession.SendKeyAndWaitRender('2', 20000)
    $s01Ok = ($liveSession.DpiState -eq 'KAPALI') -and ($liveSession.AdBlockState -eq 'AÇIK') -and (Wait-EffectiveRootLoopbackNrpt $true)
    Clear-DnsClientCache
    $ad01 = Get-SystemDnsStatus $BlockedTestDomains[0]
    $h01 = Test-HttpsHead 'https://github.com'
    Add-GateResult 'KAPI 4' 'Durum 01 (DPI KAPALI / AdBlocker AÇIK)' `
        ($(if ($s01Ok -and $ad01 -eq 9003 -and $h01.Ok) { 'PASS' } else { 'FAIL' })) `
        ("$(Get-SessionStateText $liveSession), $($BlockedTestDomains[0])=$ad01 (9003=NXDOMAIN), $($h01.Text)")

    # 4) 11: DPI AÇIK / AdBlocker AÇIK (WinDivert + NRPT birlikte!)
    [void]$liveSession.SendKeyAndWaitRender('1', 20000)
    $s11Ok = ($liveSession.DpiState -eq 'AÇIK') -and ($liveSession.AdBlockState -eq 'AÇIK') -and (Wait-EffectiveRootLoopbackNrpt $true)
    Clear-DnsClientCache
    $ad11 = Get-SystemDnsStatus $BlockedTestDomains[1]
    $r11A = Resolve-SystemDns 'cloudflare.com' 'A'
    $r11AAAA = Resolve-SystemDns 'google.com' 'AAAA'
    $h11 = Test-HttpsHead 'https://github.com'
    Add-GateResult 'KAPI 4' 'Durum 11 (DPI AÇIK / AdBlocker AÇIK)' `
        ($(if ($s11Ok -and $ad11 -eq 9003 -and $r11A.Addresses.Count -gt 0 -and $r11AAAA.Addresses.Count -gt 0 -and $h11.Ok) { 'PASS' } else { 'FAIL' })) `
        ("$(Get-SessionStateText $liveSession), $($BlockedTestDomains[1])=$ad11 (9003=NXDOMAIN), cloudflare.com A=$($r11A.Text), google.com AAAA=$($r11AAAA.Text), $($h11.Text)")

    # Tekil kapatma izolasyonu: 11 -> 10 (AdBlocker kapat, DPI acik kalsin) ve 11 -> 01 (DPI kapat, AdBlocker acik kalsin)
    [void]$liveSession.SendKeyAndWaitRender('2', 20000)
    $iso10 = ($liveSession.DpiState -eq 'AÇIK') -and ($liveSession.AdBlockState -eq 'KAPALI') -and (Wait-EffectiveRootLoopbackNrpt $false)
    Clear-DnsClientCache
    $hIso10 = Test-HttpsHead 'https://github.com'
    Add-GateResult 'KAPI 4' 'Bağımsız Tekil Kapatma (11->10)' `
        ($(if ($iso10 -and $hIso10.Ok) { 'PASS' } else { 'FAIL' })) `
        ("$(Get-SessionStateText $liveSession), $($hIso10.Text)")

    [void]$liveSession.SendKeyAndWaitRender('2', 20000)
    [void]$liveSession.SendKeyAndWaitRender('1', 20000)
    $iso01 = ($liveSession.DpiState -eq 'KAPALI') -and ($liveSession.AdBlockState -eq 'AÇIK') -and (Wait-EffectiveRootLoopbackNrpt $true)
    Clear-DnsClientCache
    $adIso01 = Get-SystemDnsStatus $BlockedTestDomains[0]
    Add-GateResult 'KAPI 4' 'Bağımsız Tekil Kapatma (11->01)' `
        ($(if ($iso01 -and $adIso01 -eq 9003) { 'PASS' } else { 'FAIL' })) `
        ("$(Get-SessionStateText $liveSession), $($BlockedTestDomains[0])=$adIso01 (9003=NXDOMAIN)")

    # ==========================================================================
    # KAPI 5: TEMİZ KAPANIŞ VE BİTİŞ BÜTÜNLÜĞÜ
    # ==========================================================================
    Write-Host "`n--- KAPI 5: Temiz Kapanış ve Bitiş Bütünlüğü ---"

    $cleanQuit = $liveSession.QuitCleanly(15000)
    $quitDetail = if ($liveSession.HasExited) { "Çıkış kodu = $($liveSession.ExitCode)" } else { 'Süreç 15 sn içinde kapanmadı' }
    $liveSession.Dispose()
    $liveSession = $null

    Add-GateResult 'KAPI 5' 'Normal Terminal Çıkışı (Q)' ($(if ($cleanQuit) { 'PASS' } else { 'FAIL' })) $quitDetail
    $lingeringCount = Wait-TerminalProcessesGone

    $finalSubKeys = @(Get-NrptSubKeyNames)
    $finalOwned = @(Get-EtodpxNrptSubKeys)
    $effectiveClean = Wait-EffectiveRootLoopbackNrpt $false
    $sameNrptKeys = (($baselineSubKeys -join '|') -eq ($finalSubKeys -join '|')) -and ($finalOwned.Count -eq 0) -and $effectiveClean
    # Deger farki yalnizca raporlanir: Tailscale kendi kuralini test sirasinda mesru olarak guncelleyebilir.
    $sameNrptValues = (Get-NrptValueSnapshotText) -ceq $baselineNrptValues
    Add-GateResult 'KAPI 5' 'HKLM NRPT Başlangıç Anlık Görüntüsü Eşleşmesi' `
        ($(if ($sameNrptKeys) { 'PASS' } else { 'FAIL' })) `
        ("Yetim EtoDPX anahtarı = $($finalOwned.Count), etkin tablo temiz=$effectiveClean, başlangıç=[$($baselineSubKeys -join ', ')], bitiş=[$($finalSubKeys -join ', ')], değerler aynı=$sameNrptValues")

    $sameAdapterDns = (Get-AdapterDnsSnapshotText) -eq $baselineAdapterDns
    $sameHosts = (Get-FileSha256 $HostsFilePath) -eq $baselineHostsHash
    Add-GateResult 'KAPI 5' 'Adaptör DNS ve etc\hosts Değişmezlik Kanıtı' `
        ($(if ($sameAdapterDns -and $sameHosts) { 'PASS' } else { 'FAIL' })) `
        "Adaptör IPv4/IPv6 DNS adresleri aynı=$sameAdapterDns, hosts SHA-256 aynı=$sameHosts"

    # WinDivert surucusunun yuklu kalmasi kusur degildir; servis durumu yalnizca bilgi olarak yazilir.
    Add-GateResult 'KAPI 5' 'Asılı Süreç / Bekçi Kontrolü' `
        ($(if ($lingeringCount -eq 0) { 'PASS' } else { 'FAIL' })) `
        ("Kalan etodpx-terminal / --koruyucu süreci = $lingeringCount (bilgi: WinDivert servisi başlangıç=$baselineWinDivert, bitiş=$(Get-WinDivertServiceState))")

    $finalProtDiff = Get-ProtectedFilesGitDiff
    Add-GateResult 'KAPI 5' 'Korunan Kaynak Dosyalar Bitiş git diff Kontrolü' `
        ($(if ($finalProtDiff.Length -eq 0) { 'PASS' } else { 'FAIL' })) `
        "git diff = $($finalProtDiff.Length) bayt"

    # Olu adam sigortasini guvenle devre disi birak
    [IO.File]::WriteAllText($disarmFile, 'OK')
    if ($null -ne $watchdogProc -and -not $watchdogProc.HasExited) {
        [void]$watchdogProc.WaitForExit(2000)
    }
    Remove-Item -LiteralPath $disarmFile, $leaseFile, $watchdogScriptPath -Force -ErrorAction SilentlyContinue

    # Canli rapor yazimi
    $reportLines = @(
        '# EtoDPX Next — Faz 3 Canlı Windows 11 Kabul Testi Raporu',
        '',
        ("**Tarih:** {0}  " -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz')),
        '**Genel Durum:** `PASS` *(Tüm Ön-Uçuş ve 6 Canlı Kabul Kapısı Yönetici Windows 11 ortamında doğrulandı)*',
        '',
        '## 1. Canlı Ölçüm Özeti',
        '',
        ('| Metrik | Ölçülen Değer |'),
        ('|---|---|'),
        ('| **İndirilen HaGeZi Multi PRO Kural Sayısı** | **{0:N0}** (`{1:F2} MiB`, `{2} ms`) |' -f $script:Metrics['HaGeZiRules'], ($script:Metrics['HaGeZiBytes'] / 1MB), $script:Metrics['HaGeZiDownloadMs']),
        ('| **Windows 11 `Dnscache` Etkin NRPT Algılama Süresi** | **{0} ms** |' -f $script:Metrics['EffectiveDetectMs']),
        ('| **Canlı HaGeZi Multi PRO Bellek Tüketimi (`WorkingSet64` / `Private`)** | **{0} MiB / {1} MiB** |' -f $script:Metrics['LiveProWsMiB'], $script:Metrics['LiveProPrivMiB']),
        ('| **Canlı `HKLM` Üzerinde `taskkill /F` Bekçi Kurtarma Süresi** | **{0} ms** |' -f $script:Metrics['TaskkillRecoveryMs']),
        '',
        '## 2. Kapı Bazlı Doğrulama Tablosu',
        '',
        '| Kapı | Kontrol | Durum | Kanıt / Ayrıntı |',
        '|---|---|---|---|'
    )
    foreach ($r in $script:Results) {
        $reportLines += ('| **{0}** | {1} | **`{2}`** | {3} |' -f $r.Gate, $r.Check, $r.Status, ($r.Detail -replace '\|', '/'))
    }
    [IO.File]::WriteAllLines($ReportPath, $reportLines, (New-Object System.Text.UTF8Encoding($true)))

    if (Test-Path -LiteralPath $Phase2ReportPath) {
        $p2 = [IO.File]::ReadAllText($Phase2ReportPath, [Text.Encoding]::UTF8)
        $p2Updated = $p2.Replace(
            '| **Canlı Windows 11 `HKLM` NRPT + Canlı Ağ / Oturum Kapatma** | İzole VM gerekli (ana makinede VM yok) | — | — | **PENDING** |',
            ('| **Canlı Windows 11 `HKLM` NRPT + `WinDivert` + `taskkill /F` Kabulü** | `tools\adblock\verify-live-win11.ps1` | **{0}** | 0 | **PASS** |' -f $script:Results.Count)
        )
        if ($p2Updated -ne $p2) {
            [IO.File]::WriteAllText($Phase2ReportPath, $p2Updated, (New-Object System.Text.UTF8Encoding($true)))
        }
    }

    $cleanCompleted = $true

    Write-Host ""
    Write-Host "========================================================================" -ForegroundColor Green
    Write-Host " TÜM CANLI WINDOWS 11 KABUL KAPILARI BAŞARIYLA GEÇTİ (PASS)" -ForegroundColor Green
    Write-Host " Rapor: $ReportPath" -ForegroundColor Cyan
    Write-Host "========================================================================" -ForegroundColor Green
    exit 0
}
catch {
    Write-Host "`n[ACİL GERİ ALMA] Hata yakalandı, canlı NRPT temizleniyor: $($_.Exception.Message)" -ForegroundColor Red
    throw
}
finally {
    if (-not $cleanCompleted) {
        if ($null -ne $liveSession) {
            try { $liveSession.Dispose() } catch { }
            $liveSession = $null
        }
        try {
            Get-Process -Name 'etodpx-terminal' -ErrorAction SilentlyContinue |
                Stop-Process -Force -ErrorAction SilentlyContinue
        } catch { }
        try { & $TerminalExe '--geri-al' | Out-Null } catch { }
        try {
            Get-EtodpxNrptSubKeys | ForEach-Object {
                Remove-Item -LiteralPath $_.PSPath -Recurse -Force -ErrorAction SilentlyContinue
            }
            Clear-DnsClientCache -ErrorAction SilentlyContinue
        } catch { }
        try {
            if (-not (Test-Path -LiteralPath $disarmFile)) {
                [IO.File]::WriteAllText($disarmFile, 'DISARMED_BY_FINALLY')
            }
            if ($null -ne $watchdogProc -and -not $watchdogProc.HasExited) {
                [void]$watchdogProc.WaitForExit(1500)
            }
            Remove-Item -LiteralPath $disarmFile, $leaseFile, $watchdogScriptPath -Force -ErrorAction SilentlyContinue
        } catch { }
    }
}
