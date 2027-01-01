using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Etodpx.AdBlock
{
    internal interface IDnsUpstream
    {
        int Forward(byte[] query, int queryLength, bool preferTcp, byte[] responseBuffer);
        Task<int> ForwardAsync(byte[] query, int queryLength, bool preferTcp, byte[] responseBuffer, CancellationToken ct);
        string[] GetFailoverServers();
        void Refresh();
    }

    // Kriptografik rastgele DNS Transaction ID ureticisi ve RFC 5452 yanit dogrulayicisi.
    internal static class DnsWireSecurity
    {
        private static readonly RNGCryptoServiceProvider s_rng = new RNGCryptoServiceProvider();
        private static readonly object s_rngLock = new object();
        private static readonly byte[] s_pool = new byte[512];
        private static int s_poolPos = 512;

        internal static ushort NextCryptoTxId()
        {
            lock (s_rngLock)
            {
                if (s_poolPos > s_pool.Length - 2)
                {
                    s_rng.GetBytes(s_pool);
                    s_poolPos = 0;
                }
                ushort id = (ushort)((s_pool[s_poolPos] << 8) | s_pool[s_poolPos + 1]);
                s_poolPos += 2;
                return id;
            }
        }

        // Giden sorgudaki tek soru bolumunun bitis indeksini (pos + 5) bulur.
        internal static bool TryMeasureQuestionEnd(byte[] packet, int length, out int questionEnd)
        {
            questionEnd = 0;
            if (packet == null || length < 17 || length > packet.Length) return false;
            if (packet[4] != 0 || packet[5] != 1) return false;

            int pos = 12;
            int totalWireName = 0;
            while (pos < length && packet[pos] != 0)
            {
                int labelLen = packet[pos++];
                if (labelLen <= 0 || labelLen > 63 || pos + labelLen > length || pos + labelLen > 266)
                    return false;
                totalWireName += 1 + labelLen;
                if (totalWireName > 254) return false;
                pos += labelLen;
            }
            if (pos + 5 > length || packet[pos] != 0) return false;
            questionEnd = pos + 5;
            return true;
        }

        // RFC 5452 + yapisal tel formati butunluk denetimi:
        // TXID, QR=1, OPCODE, QDCOUNT=1, Soru bolumu (QNAME harf duyarsiz + QTYPE + QCLASS) eslesmesi
        // ve kesik olmayan (TC=0) yanitlarda tum RR basliklari ile sikistirma isaretcilerinin (döngü / tasma yok) gecerliligini dogrular.
        internal static bool VerifyResponseMatchesQuery(
            byte[] query, int questionEnd, ushort expectedTxId, byte[] response, int responseLen)
        {
            if (query == null || response == null) return false;
            if (questionEnd < 17 || questionEnd > query.Length ||
                responseLen < questionEnd || responseLen > response.Length)
                return false;

            ushort gotTx = (ushort)((response[0] << 8) | response[1]);
            if (gotTx != expectedTxId) return false;

            // QR = 1 (yanit) ve OPCODE eslesmeli.
            if ((response[2] & 0x80) == 0) return false;
            if ((response[2] & 0x78) != (query[2] & 0x78)) return false;

            // QDCOUNT = 1 olmali.
            if (response[4] != 0 || response[5] != 1) return false;

            // QNAME baytlari [12 .. questionEnd - 5]: etiket uzunluklari birebir, ASCII harfler harf duyarsiz eslesmeli.
            int qnameEnd = questionEnd - 4;
            int pos = 12;
            while (pos < qnameEnd)
            {
                byte qLen = query[pos];
                byte rLen = response[pos];
                if (qLen != rLen) return false;
                pos++;
                if (qLen == 0) break;
                for (int i = 0; i < qLen; i++)
                {
                    if (ToLowerAsciiByte(query[pos + i]) != ToLowerAsciiByte(response[pos + i]))
                        return false;
                }
                pos += qLen;
            }
            if (pos != qnameEnd) return false;

            // QTYPE (2 bayt) ve QCLASS (2 bayt) birebir ayni olmali.
            if (response[qnameEnd] != query[qnameEnd] ||
                response[qnameEnd + 1] != query[qnameEnd + 1] ||
                response[qnameEnd + 2] != query[qnameEnd + 2] ||
                response[qnameEnd + 3] != query[qnameEnd + 3])
            {
                return false;
            }

            // TC=0 (kesik olmayan tam yanit) ise ANCOUNT + NSCOUNT + ARCOUNT kayit cercevelerini ve isim isaretcilerini dogrula.
            if ((response[2] & 0x02) == 0)
            {
                if (!ValidateResourceRecordFraming(response, responseLen, questionEnd))
                    return false;
            }

            return true;
        }

        internal static bool ValidateResourceRecordFraming(byte[] packet, int length, int startOffset)
        {
            if (packet == null || startOffset < 12 || length < startOffset || length > packet.Length)
                return false;

            int anCount = (packet[6] << 8) | packet[7];
            int nsCount = (packet[8] << 8) | packet[9];
            int arCount = (packet[10] << 8) | packet[11];
            int totalRrs = anCount + nsCount + arCount;

            int pos = startOffset;
            for (int i = 0; i < totalRrs; i++)
            {
                if (!TrySkipWireDomainName(packet, length, ref pos))
                    return false;
                if (pos + 10 > length)
                    return false;

                int rdLen = (packet[pos + 8] << 8) | packet[pos + 9];
                pos += 10;
                if (rdLen < 0 || pos > length - rdLen)
                    return false;
                pos += rdLen;
            }

            return true;
        }

        // RFC 1035 isim ve sikistirma isaretcisi dogrulayicisi:
        // Yalnizca geriye donuk isaretcilere (12 <= target < cur) ve en fazla 16 sicramaya izin verir;
        // boylece 0xC0 0x0C kendine isaret, ileri isaretci veya cok halkali donguler matematiksel olarak imkansizdir.
        internal static bool TrySkipWireDomainName(byte[] packet, int length, ref int pos)
        {
            if (packet == null || pos < 12 || pos >= length || length > packet.Length)
                return false;

            int cur = pos;
            int nextPos = -1;
            bool jumped = false;
            int jumps = 0;
            int expandedBytes = 0;

            while (true)
            {
                if (cur >= length) return false;
                byte b = packet[cur];

                if (b == 0)
                {
                    if (!jumped) nextPos = cur + 1;
                    pos = nextPos;
                    return true;
                }

                int prefixBits = b & 0xC0;
                if (prefixBits == 0xC0)
                {
                    if (cur + 1 >= length) return false;
                    int target = ((b & 0x3F) << 8) | packet[cur + 1];
                    if (target < 12 || target >= cur) return false;
                    if (++jumps > 16) return false;
                    if (!jumped)
                    {
                        nextPos = cur + 2;
                        jumped = true;
                    }
                    cur = target;
                    continue;
                }

                // 0x40 veya 0x80 ayrilmis etiket tipleri reddedilir.
                if (prefixBits != 0)
                    return false;

                if (cur + 1 + b > length)
                    return false;
                expandedBytes += 1 + b;
                if (expandedBytes > 254)
                    return false;
                cur += 1 + b;
            }
        }

        private static byte ToLowerAsciiByte(byte b)
        {
            return (b >= (byte)'A' && b <= (byte)'Z') ? (byte)(b + 32) : b;
        }
    }

    // Windows 11 ve NetworkRepair.cs uyumlu DoH kayit semasi okuyucusu
    // (InterfaceSpecificParameters\...\DohInterfaceSettings + DohWellKnownServers + Parameters\Doh).
    internal sealed class DohRegistrySnapshot
    {
        private readonly HashSet<string> _activeInterfaceIpPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _activeGlobalIps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _templates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public bool ForceDohFromConfig;
        public string CustomConfigTemplate;

        internal static string CanonicalIpKey(string rawIp)
        {
            if (string.IsNullOrEmpty(rawIp)) return string.Empty;
            IPAddress parsed;
            if (IPAddress.TryParse(rawIp.Trim(), out parsed))
                return parsed.ToString();
            return rawIp.Trim();
        }

        internal static string NormalizeGuidKey(string guidText)
        {
            if (string.IsNullOrEmpty(guidText)) return string.Empty;
            string g = guidText.Trim();
            if (!g.StartsWith("{", StringComparison.Ordinal)) g = "{" + g;
            if (!g.EndsWith("}", StringComparison.Ordinal)) g = g + "}";
            return g;
        }

        internal static bool IsValidHttpsTemplate(string rawTemplate)
        {
            if (string.IsNullOrEmpty(rawTemplate)) return false;
            string cleaned = rawTemplate.Trim();
            int brace = cleaned.IndexOf('{');
            if (brace > 0) cleaned = cleaned.Substring(0, brace);

            Uri uri;
            return Uri.TryCreate(cleaned, UriKind.Absolute, out uri) &&
                   string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase) &&
                   !string.IsNullOrEmpty(uri.Host);
        }

        internal void MarkInterfaceDohActive(string interfaceGuid, string ip, string optionalTemplate)
        {
            string canonIp = CanonicalIpKey(ip);
            if (canonIp.Length == 0) return;
            string normGuid = NormalizeGuidKey(interfaceGuid);
            if (normGuid.Length > 0)
                _activeInterfaceIpPairs.Add(normGuid + "|" + canonIp);
            else
                _activeGlobalIps.Add(canonIp);

            if (IsValidHttpsTemplate(optionalTemplate))
                _templates[canonIp] = optionalTemplate.Trim();
        }

        internal void MarkGlobalDoh(string ip, string template, bool active)
        {
            string canonIp = CanonicalIpKey(ip);
            if (canonIp.Length == 0) return;
            if (IsValidHttpsTemplate(template) && !_templates.ContainsKey(canonIp))
                _templates[canonIp] = template.Trim();
            if (active)
                _activeGlobalIps.Add(canonIp);
        }

        internal bool IsDohActive(string interfaceGuid, IPAddress ip)
        {
            if (ip == null) return false;
            string canonIp = ip.ToString();
            if (_activeGlobalIps.Contains(canonIp)) return true;
            if (!string.IsNullOrEmpty(interfaceGuid))
            {
                string key = NormalizeGuidKey(interfaceGuid) + "|" + canonIp;
                if (_activeInterfaceIpPairs.Contains(key)) return true;
            }
            return false;
        }

        internal string GetTemplate(IPAddress ip)
        {
            if (ip == null) return null;
            string tpl;
            return _templates.TryGetValue(ip.ToString(), out tpl) ? tpl : null;
        }

        internal static DohRegistrySnapshot ReadFromRegistry(RegistryKey hiveRoot, string dnscacheBaseSubKey, string appDir)
        {
            var snap = new DohRegistrySnapshot();
            ReadAdblockDohConfig(appDir, snap);
            ReadManagedBackupDohIps(appDir, snap);

            if (hiveRoot == null || string.IsNullOrEmpty(dnscacheBaseSubKey))
                return snap;

            try
            {
                using (RegistryKey dnscache = hiveRoot.OpenSubKey(dnscacheBaseSubKey, false))
                {
                    if (dnscache == null) return snap;

                    // 1) Parameters\DohWellKnownServers\<IP> (varsayilan katalog) ve Parameters\Doh\<IP> (Set-DnsClientDohServerAddress)
                    ReadGlobalServerTable(dnscache, @"Parameters\DohWellKnownServers", false, snap);
                    ReadGlobalServerTable(dnscache, @"Parameters\Doh", true, snap);

                    // 2) InterfaceSpecificParameters\{InterfaceGuid}\DohInterfaceSettings\Doh\<IP> ve Doh6\<IPv6>
                    using (RegistryKey isp = dnscache.OpenSubKey("InterfaceSpecificParameters", false))
                    {
                        if (isp != null)
                        {
                            string[] ifGuids = isp.GetSubKeyNames();
                            for (int i = 0; i < ifGuids.Length; i++)
                            {
                                string ifGuid = ifGuids[i];
                                ReadInterfaceDohFamily(isp, ifGuid, @"DohInterfaceSettings\Doh", snap);
                                ReadInterfaceDohFamily(isp, ifGuid, @"DohInterfaceSettings\Doh6", snap);
                            }
                        }
                    }
                }
            }
            catch { }

            return snap;
        }

        private static void ReadGlobalServerTable(RegistryKey dnscache, string relPath, bool customTable, DohRegistrySnapshot snap)
        {
            using (RegistryKey table = dnscache.OpenSubKey(relPath, false))
            {
                if (table == null) return;
                string[] ips = table.GetSubKeyNames();
                for (int i = 0; i < ips.Length; i++)
                {
                    string ipKey = ips[i];
                    using (RegistryKey sub = table.OpenSubKey(ipKey, false))
                    {
                        if (sub == null) continue;
                        string tpl = ReadTemplateValue(sub);
                        ulong flags;
                        bool hasFlags = TryReadUlongValue(sub, "DohFlags", out flags) ||
                                        TryReadUlongValue(sub, "Flags", out flags);

                        // Parameters\Doh (Set-DnsClientDohServerAddress / NetworkRepair.cs) altinda sifirdan farkli bayrak
                        // veya bayraksiz gecerli HTTPS sablonu aktif kabul edilir.
                        // DohWellKnownServers ise yalnizca sifirdan farkli bayrak varsa makine genelinde aktiftir (aksi halde yalnizca sablon katalogudur).
                        bool active = (hasFlags && flags != 0UL) ||
                                      (customTable && !hasFlags && IsValidHttpsTemplate(tpl));
                        snap.MarkGlobalDoh(ipKey, tpl, active);
                    }
                }
            }
        }

        private static void ReadInterfaceDohFamily(RegistryKey isp, string ifGuid, string familyRelPath, DohRegistrySnapshot snap)
        {
            using (RegistryKey familyKey = isp.OpenSubKey(ifGuid + @"\" + familyRelPath, false))
            {
                if (familyKey == null) return;
                string[] ips = familyKey.GetSubKeyNames();
                for (int i = 0; i < ips.Length; i++)
                {
                    string ipKey = ips[i];
                    using (RegistryKey ipSub = familyKey.OpenSubKey(ipKey, false))
                    {
                        if (ipSub == null) continue;
                        string tpl = ReadTemplateValue(ipSub);
                        ulong dohFlags;
                        bool hasNonZeroFlags = (TryReadUlongValue(ipSub, "DohFlags", out dohFlags) && dohFlags != 0UL) ||
                                               (TryReadUlongValue(ipSub, "Flags", out dohFlags) && dohFlags != 0UL);
                        bool hasValidTpl = IsValidHttpsTemplate(tpl);

                        // DohFlags != 0 (Otomatik / Manuel / Sifreleme zorunlu veya tercihli) VEYA gecerli HTTPS sablonu varsa aktif et.
                        if (hasNonZeroFlags || hasValidTpl)
                        {
                            snap.MarkInterfaceDohActive(ifGuid, ipKey, hasValidTpl ? tpl : null);
                        }
                    }
                }
            }
        }

        private static string ReadTemplateValue(RegistryKey key)
        {
            string tpl = key.GetValue("DohTemplate") as string;
            if (string.IsNullOrEmpty(tpl))
                tpl = key.GetValue("Template") as string;
            return tpl;
        }

        private static bool TryReadUlongValue(RegistryKey key, string valueName, out ulong result)
        {
            result = 0UL;
            object raw = key.GetValue(valueName);
            if (raw == null) return false;
            if (raw is long) { result = unchecked((ulong)(long)raw); return true; }
            if (raw is int) { result = unchecked((ulong)(uint)(int)raw); return true; }
            if (raw is ulong) { result = (ulong)raw; return true; }
            if (raw is uint) { result = (uint)raw; return true; }
            byte[] bytes = raw as byte[];
            if (bytes != null)
            {
                if (bytes.Length >= 8) { result = BitConverter.ToUInt64(bytes, 0); return true; }
                if (bytes.Length >= 4) { result = BitConverter.ToUInt32(bytes, 0); return true; }
            }
            ulong parsed;
            if (ulong.TryParse(raw.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
            {
                result = parsed;
                return true;
            }
            return false;
        }

        private static void ReadAdblockDohConfig(string appDir, DohRegistrySnapshot snap)
        {
            if (string.IsNullOrEmpty(appDir)) return;
            string confPath = Path.Combine(appDir, "adblock.conf");
            if (!File.Exists(confPath)) return;
            try
            {
                foreach (string raw in File.ReadAllLines(confPath, Encoding.UTF8))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string v = line.Substring(eq + 1).Trim();
                    if (k == "enable_doh" || k == "doh")
                    {
                        string b = v.ToLowerInvariant();
                        if (b == "1" || b == "true" || b == "on" || b == "evet")
                            snap.ForceDohFromConfig = true;
                    }
                    else if (k == "doh_template" && IsValidHttpsTemplate(v))
                    {
                        snap.CustomConfigTemplate = v.Trim();
                    }
                }
            }
            catch { }
        }

        // EtoDPX NetworkRepair ("Tek tikla duzelt") tarafindan kurulmus sifreli DNS yedegini tani.
        private static void ReadManagedBackupDohIps(string appDir, DohRegistrySnapshot snap)
        {
            if (string.IsNullOrEmpty(appDir) || !Directory.Exists(appDir)) return;
            try
            {
                string[] backups = Directory.GetFiles(appDir, "etodpx-dns-backup-*.conf");
                for (int i = 0; i < backups.Length; i++)
                {
                    foreach (string raw in File.ReadAllLines(backups[i], Encoding.UTF8))
                    {
                        if (!raw.StartsWith("managed_servers_b64=", StringComparison.Ordinal)) continue;
                        string b64 = raw.Substring("managed_servers_b64=".Length).Trim();
                        if (b64.Length == 0) continue;
                        string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                        string[] ips = decoded.Split(new[] { '\r', '\n', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        for (int j = 0; j < ips.Length; j++)
                        {
                            string wellKnown = SystemDnsUpstream.GetWellKnownDohTemplate(ips[j]);
                            if (!string.IsNullOrEmpty(wellKnown))
                                snap.MarkGlobalDoh(ips[j], wellKnown, true);
                        }
                    }
                }
            }
            catch { }
        }
    }

    // Uc basina is parcacigi guvenli HTTP/1.1 Keep-Alive SslStream baglanti havuzu.
    // RFC 5452 dogrulamasi ve okunmamis artik bayt (BufPos < BufLen) denetimi baglanti havuza iade edilmeden ONCE yapilir.
    internal sealed class DohConnectionPool : IDisposable
    {
        private const int MaxIdlePerEndpoint = 12;
        private const int MaxConcurrentPerEndpoint = 16;
        private const int MaxIdleAgeMs = 45000;
        private const int MaxHttpHeaderBytes = 8192;
        private const int MaxHttpBodyBytes = 65536;

        internal sealed class EndpointTarget
        {
            public IPAddress Address;
            public int Port;
            public string Host;
            public string Path;
            public string PoolKey;
        }

        private sealed class PooledConnection : IDisposable
        {
            public Socket Socket;
            public Stream Stream;
            public readonly byte[] ReadBuf = new byte[8192];
            public int BufPos;
            public int BufLen;
            public int LastUsedTick;
            public bool ServerRequestedClose;
            public bool RetryableStaleFailure;

            public bool IsSocketDeadOrExpired()
            {
                int age = unchecked(Environment.TickCount - LastUsedTick);
                if (age > MaxIdleAgeMs) return true;
                try
                {
                    if (Socket == null || !Socket.Connected) return true;
                    // Tamponda kalan bayt varsa veya sunucu FIN gondermisse bu baglantiyi kullanma.
                    if (BufPos < BufLen) return true;
                    if (Socket.Poll(0, SelectMode.SelectRead) && Socket.Available == 0)
                        return true;
                    return false;
                }
                catch
                {
                    return true;
                }
            }

            public void AbortSocket()
            {
                try { if (Socket != null) Socket.Close(); }
                catch { }
            }

            public void Dispose()
            {
                try { if (Stream != null) Stream.Dispose(); } catch { }
                try { if (Socket != null) Socket.Close(); } catch { }
                Stream = null;
                Socket = null;
            }
        }

        private readonly Dictionary<string, Stack<PooledConnection>> _pools =
            new Dictionary<string, Stack<PooledConnection>>(StringComparer.Ordinal);
        private readonly Dictionary<string, SemaphoreSlim> _endpointGates =
            new Dictionary<string, SemaphoreSlim>(StringComparer.Ordinal);
        private readonly object _poolLock = new object();
        private readonly RemoteCertificateValidationCallback _certCallback;
        private volatile bool _disposed;

        internal DohConnectionPool(RemoteCertificateValidationCallback customCertCallback)
        {
            _certCallback = customCertCallback ?? DefaultStrictCertValidation;
        }

        private static bool DefaultStrictCertValidation(
            object sender, X509Certificate certificate, X509Chain chain, SslPolicyErrors sslPolicyErrors)
        {
            return sslPolicyErrors == SslPolicyErrors.None;
        }

        private SemaphoreSlim GetEndpointGate(string poolKey)
        {
            lock (_poolLock)
            {
                SemaphoreSlim gate;
                if (!_endpointGates.TryGetValue(poolKey, out gate))
                {
                    gate = new SemaphoreSlim(MaxConcurrentPerEndpoint, MaxConcurrentPerEndpoint);
                    _endpointGates[poolKey] = gate;
                }
                return gate;
            }
        }

        internal async Task<int> PostDnsMessageAsync(
            EndpointTarget ep, byte[] queryPacket, int queryLength, int questionEnd, ushort expectedTxId,
            byte[] responseBuffer, CancellationToken ct)
        {
            if (_disposed || ep == null || queryPacket == null || responseBuffer == null || questionEnd < 17)
                return 0;

            SemaphoreSlim epGate = GetEndpointGate(ep.PoolKey);
            bool acquired = false;
            try
            {
                await epGate.WaitAsync(ct).ConfigureAwait(false);
                acquired = true;

                byte[] httpPayload = BuildHttpPostBytes(ep.Host, ep.Path, queryPacket, queryLength);

                for (int attempt = 0; attempt < 2; attempt++)
                {
                    if (ct.IsCancellationRequested) return 0;

                    bool wasReused = false;
                    // Ilk denemede havuzdan sicak baglanti al; eger bayat baglanti hatasi nedeniyle
                    // retryFresh (attempt == 1) calisiyorsa havuzdaki diger olasi bayat soketleri atlayip
                    // dogrudan taze TLS baglantisi kur!
                    PooledConnection conn = (attempt == 0) ? TryPopWarm(ep.PoolKey) : null;
                    if (conn != null)
                    {
                        wasReused = true;
                    }
                    else
                    {
                        conn = await ConnectNewTlsAsync(ep, ct).ConfigureAwait(false);
                        if (conn == null) return 0;
                    }

                    bool returnToPool = false;
                    bool retryFresh = false;
                    int bodyLen = 0;

                    using (ct.Register(delegate { conn.AbortSocket(); }))
                    {
                        try
                        {
                            conn.ServerRequestedClose = false;
                            conn.RetryableStaleFailure = false;
                            await conn.Stream.WriteAsync(httpPayload, 0, httpPayload.Length, ct).ConfigureAwait(false);
                            await conn.Stream.FlushAsync(ct).ConfigureAwait(false);
                            bodyLen = await ReadHttpResponseAsync(conn, responseBuffer, ct).ConfigureAwait(false);

                            if (bodyLen <= 0)
                            {
                                bodyLen = 0;
                                returnToPool = false;
                                if (wasReused && attempt == 0 && conn.RetryableStaleFailure && !ct.IsCancellationRequested)
                                    retryFresh = true;
                            }
                            else
                            {
                                // Havuza iade etmeden ONCE:
                                // 1) HTTP govdesi sonrasinda tamponda okunmamis artik bayt (stream desync) olmamali,
                                // 2) RFC 5452 soru bolumu (TXID + QR=1 + QNAME + QTYPE + QCLASS + RR yapisi) birebir eslesmeli.
                                bool hasUnreadTrailingBytes = conn.BufPos < conn.BufLen;
                                bool rfc5452Valid = bodyLen >= questionEnd &&
                                    DnsWireSecurity.VerifyResponseMatchesQuery(
                                        queryPacket, questionEnd, expectedTxId, responseBuffer, bodyLen);

                                if (hasUnreadTrailingBytes || !rfc5452Valid)
                                {
                                    bodyLen = 0;
                                    returnToPool = false;
                                }
                                else if (!conn.ServerRequestedClose)
                                {
                                    conn.LastUsedTick = Environment.TickCount;
                                    returnToPool = true;
                                }
                            }
                        }
                        catch
                        {
                            bodyLen = 0;
                            if (wasReused && attempt == 0 && !ct.IsCancellationRequested)
                                retryFresh = true;
                        }
                    }

                    if (returnToPool)
                        PushWarm(ep.PoolKey, conn);
                    else
                        conn.Dispose();

                    if (retryFresh)
                        continue;

                    return bodyLen;
                }

                return 0;
            }
            catch (OperationCanceledException)
            {
                return 0;
            }
            finally
            {
                if (acquired)
                {
                    try { epGate.Release(); } catch { }
                }
            }
        }

        private static byte[] BuildHttpPostBytes(string host, string path, byte[] query, int queryLen)
        {
            string header =
                "POST " + path + " HTTP/1.1\r\n" +
                "Host: " + host + "\r\n" +
                "Content-Type: application/dns-message\r\n" +
                "Accept: application/dns-message\r\n" +
                "Content-Length: " + queryLen.ToString(CultureInfo.InvariantCulture) + "\r\n" +
                "Connection: keep-alive\r\n\r\n";

            int hdrByteCount = Encoding.ASCII.GetByteCount(header);
            byte[] combined = new byte[hdrByteCount + queryLen];
            Encoding.ASCII.GetBytes(header, 0, header.Length, combined, 0);
            Buffer.BlockCopy(query, 0, combined, hdrByteCount, queryLen);
            return combined;
        }

        private async Task<PooledConnection> ConnectNewTlsAsync(EndpointTarget ep, CancellationToken ct)
        {
            Socket sock = null;
            SslStream ssl = null;
            try
            {
                sock = new Socket(ep.Address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                Win32HandleIsolation.DisableInheritance(sock);
                sock.NoDelay = true;

                using (ct.Register(delegate { try { sock.Close(); } catch { } }))
                {
                    await Task.Factory.FromAsync(
                        sock.BeginConnect, sock.EndConnect, new IPEndPoint(ep.Address, ep.Port), null).ConfigureAwait(false);

                    var netStream = new NetworkStream(sock, true);
                    ssl = new SslStream(netStream, false, _certCallback);
                    await ssl.AuthenticateAsClientAsync(ep.Host, null, SslProtocols.Tls12, false).ConfigureAwait(false);
                }

                return new PooledConnection
                {
                    Socket = sock,
                    Stream = ssl,
                    LastUsedTick = Environment.TickCount
                };
            }
            catch
            {
                if (ssl != null) { try { ssl.Dispose(); } catch { } }
                if (sock != null) { try { sock.Close(); } catch { } }
                return null;
            }
        }

        private PooledConnection TryPopWarm(string key)
        {
            while (true)
            {
                PooledConnection candidate = null;
                lock (_poolLock)
                {
                    Stack<PooledConnection> stack;
                    if (_pools.TryGetValue(key, out stack) && stack.Count > 0)
                        candidate = stack.Pop();
                }
                if (candidate == null) return null;
                if (!candidate.IsSocketDeadOrExpired())
                    return candidate;
                candidate.Dispose();
            }
        }

        private void PushWarm(string key, PooledConnection conn)
        {
            if (_disposed)
            {
                conn.Dispose();
                return;
            }

            bool kept = false;
            lock (_poolLock)
            {
                if (!_disposed)
                {
                    Stack<PooledConnection> stack;
                    if (!_pools.TryGetValue(key, out stack))
                    {
                        stack = new Stack<PooledConnection>(MaxIdlePerEndpoint);
                        _pools[key] = stack;
                    }
                    if (stack.Count < MaxIdlePerEndpoint)
                    {
                        stack.Push(conn);
                        kept = true;
                    }
                }
            }

            if (!kept) conn.Dispose();
        }

        private static async Task<int> ReadHttpResponseAsync(
            PooledConnection conn, byte[] responseBuffer, CancellationToken ct)
        {
            // 1) Basliklari \r\n\r\n sinirina kadar oku.
            byte[] hdrScratch = new byte[MaxHttpHeaderBytes];
            int hdrLen = 0;
            int headerEnd = -1;

            while (headerEnd < 0)
            {
                if (conn.BufPos >= conn.BufLen)
                {
                    int r = await conn.Stream.ReadAsync(conn.ReadBuf, 0, conn.ReadBuf.Length, ct).ConfigureAwait(false);
                    if (r <= 0) throw new EndOfStreamException("DoH sunucusu bağlantıyı kapattı.");
                    conn.BufPos = 0;
                    conn.BufLen = r;
                }

                while (conn.BufPos < conn.BufLen)
                {
                    if (hdrLen >= MaxHttpHeaderBytes)
                    {
                        conn.ServerRequestedClose = true;
                        return 0;
                    }
                    byte b = conn.ReadBuf[conn.BufPos++];
                    hdrScratch[hdrLen++] = b;
                    if (hdrLen >= 4 &&
                        hdrScratch[hdrLen - 4] == (byte)'\r' &&
                        hdrScratch[hdrLen - 3] == (byte)'\n' &&
                        hdrScratch[hdrLen - 2] == (byte)'\r' &&
                        hdrScratch[hdrLen - 1] == (byte)'\n')
                    {
                        headerEnd = hdrLen;
                        break;
                    }
                }
            }

            string headerText = Encoding.ASCII.GetString(hdrScratch, 0, headerEnd);
            string[] lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0)
            {
                conn.ServerRequestedClose = true;
                return 0;
            }

            string statusLine = lines[0];
            bool isHttp10 = statusLine.StartsWith("HTTP/1.0 ", StringComparison.Ordinal);
            if (!statusLine.StartsWith("HTTP/1.1 200", StringComparison.Ordinal) &&
                !statusLine.StartsWith("HTTP/1.0 200", StringComparison.Ordinal))
            {
                conn.ServerRequestedClose = true;
                if (statusLine.StartsWith("HTTP/1.1 408", StringComparison.Ordinal) ||
                    statusLine.StartsWith("HTTP/1.1 421", StringComparison.Ordinal) ||
                    statusLine.StartsWith("HTTP/1.1 502", StringComparison.Ordinal) ||
                    statusLine.StartsWith("HTTP/1.1 503", StringComparison.Ordinal) ||
                    statusLine.StartsWith("HTTP/1.1 504", StringComparison.Ordinal))
                {
                    conn.RetryableStaleFailure = true;
                }
                return 0;
            }

            int contentLength = -1;
            bool sawContentLength = false;
            bool sawTransferEncoding = false;
            bool isChunked = false;
            bool explicitKeepAlive = false;
            bool explicitClose = false;

            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon <= 0) continue;
                string name = lines[i].Substring(0, colon).Trim();
                string val = lines[i].Substring(colon + 1).Trim();

                if (string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    int parsedCl;
                    if (!int.TryParse(val, NumberStyles.None, CultureInfo.InvariantCulture, out parsedCl) || parsedCl < 0)
                    {
                        conn.ServerRequestedClose = true;
                        return 0;
                    }
                    if (sawContentLength && parsedCl != contentLength)
                    {
                        conn.ServerRequestedClose = true;
                        return 0;
                    }
                    sawContentLength = true;
                    contentLength = parsedCl;
                }
                else if (string.Equals(name, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                {
                    sawTransferEncoding = true;
                    if (val.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        isChunked = true;
                    }
                    else
                    {
                        conn.ServerRequestedClose = true;
                        return 0;
                    }
                }
                else if (string.Equals(name, "Connection", StringComparison.OrdinalIgnoreCase))
                {
                    if (val.IndexOf("close", StringComparison.OrdinalIgnoreCase) >= 0)
                        explicitClose = true;
                    else if (val.IndexOf("keep-alive", StringComparison.OrdinalIgnoreCase) >= 0)
                        explicitKeepAlive = true;
                }
            }

            // RFC 7230 3.3.3: Hem Transfer-Encoding hem Content-Length tasiyan yanitlari (HTTP smuggling riski) reddet.
            if (sawTransferEncoding && sawContentLength)
            {
                conn.ServerRequestedClose = true;
                return 0;
            }

            if (explicitClose || (isHttp10 && !explicitKeepAlive))
                conn.ServerRequestedClose = true;

            int maxAllowed = Math.Min(MaxHttpBodyBytes, responseBuffer.Length);

            // 2A) Transfer-Encoding: chunked govde okuma
            if (isChunked)
            {
                int totalBody = 0;
                while (true)
                {
                    string sizeLine = await ReadLineBufferedAsync(conn, 256, ct).ConfigureAwait(false);
                    if (sizeLine == null)
                    {
                        conn.ServerRequestedClose = true;
                        return 0;
                    }
                    int semi = sizeLine.IndexOf(';');
                    string hexPart = (semi >= 0 ? sizeLine.Substring(0, semi) : sizeLine).Trim();
                    int chunkSize;
                    if (!int.TryParse(hexPart, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out chunkSize) ||
                        chunkSize < 0)
                    {
                        conn.ServerRequestedClose = true;
                        return 0;
                    }

                    if (chunkSize == 0)
                    {
                        // Son 0\r\n sonrasi varsa trailer basliklarini bos satira (\r\n) kadar tuket.
                        while (true)
                        {
                            string trailer = await ReadLineBufferedAsync(conn, 512, ct).ConfigureAwait(false);
                            if (trailer == null)
                            {
                                conn.ServerRequestedClose = true;
                                return 0;
                            }
                            if (trailer.Length == 0) break;
                        }
                        break;
                    }

                    // Tam sayi tasmasi (chunkSize = 0x7FFFFFFF) korumali ust sinir denetimi.
                    if (chunkSize > maxAllowed - totalBody)
                    {
                        conn.ServerRequestedClose = true;
                        return 0;
                    }

                    bool okChunk = await ReadExactBufferedAsync(conn, responseBuffer, totalBody, chunkSize, ct).ConfigureAwait(false);
                    if (!okChunk)
                    {
                        conn.ServerRequestedClose = true;
                        return 0;
                    }
                    totalBody += chunkSize;

                    // Parca sonu \r\n dogrula.
                    byte[] crlf = new byte[2];
                    if (!await ReadExactBufferedAsync(conn, crlf, 0, 2, ct).ConfigureAwait(false) ||
                        crlf[0] != (byte)'\r' || crlf[1] != (byte)'\n')
                    {
                        conn.ServerRequestedClose = true;
                        return 0;
                    }
                }
                return totalBody >= 12 ? totalBody : 0;
            }

            // 2B) Content-Length govde okuma
            if (contentLength >= 0)
            {
                if (contentLength < 12 || contentLength > maxAllowed)
                {
                    conn.ServerRequestedClose = true;
                    return 0;
                }
                bool ok = await ReadExactBufferedAsync(conn, responseBuffer, 0, contentLength, ct).ConfigureAwait(false);
                if (!ok)
                {
                    conn.ServerRequestedClose = true;
                    return 0;
                }
                return contentLength;
            }

            // 2C) Uzunluk yoksa yalnizca Connection: close ile EOF'a kadar (64 KiB sinirli) oku.
            conn.ServerRequestedClose = true;
            int pos = 0;
            while (pos < maxAllowed)
            {
                if (conn.BufPos < conn.BufLen)
                {
                    int avail = Math.Min(conn.BufLen - conn.BufPos, maxAllowed - pos);
                    Buffer.BlockCopy(conn.ReadBuf, conn.BufPos, responseBuffer, pos, avail);
                    conn.BufPos += avail;
                    pos += avail;
                    continue;
                }
                int r = await conn.Stream.ReadAsync(responseBuffer, pos, maxAllowed - pos, ct).ConfigureAwait(false);
                if (r <= 0) break;
                pos += r;
            }
            return pos >= 12 ? pos : 0;
        }

        private static async Task<bool> ReadExactBufferedAsync(
            PooledConnection conn, byte[] dest, int offset, int count, CancellationToken ct)
        {
            int copied = 0;
            while (copied < count)
            {
                if (conn.BufPos < conn.BufLen)
                {
                    int n = Math.Min(conn.BufLen - conn.BufPos, count - copied);
                    Buffer.BlockCopy(conn.ReadBuf, conn.BufPos, dest, offset + copied, n);
                    conn.BufPos += n;
                    copied += n;
                    continue;
                }

                int r = await conn.Stream.ReadAsync(conn.ReadBuf, 0, conn.ReadBuf.Length, ct).ConfigureAwait(false);
                if (r <= 0)
                {
                    conn.RetryableStaleFailure = true;
                    return false;
                }
                conn.BufPos = 0;
                conn.BufLen = r;
            }
            return true;
        }

        private static async Task<string> ReadLineBufferedAsync(
            PooledConnection conn, int maxLineBytes, CancellationToken ct)
        {
            byte[] lineBuf = new byte[maxLineBytes];
            int len = 0;
            while (true)
            {
                if (conn.BufPos >= conn.BufLen)
                {
                    int r = await conn.Stream.ReadAsync(conn.ReadBuf, 0, conn.ReadBuf.Length, ct).ConfigureAwait(false);
                    if (r <= 0)
                    {
                        conn.RetryableStaleFailure = true;
                        return null;
                    }
                    conn.BufPos = 0;
                    conn.BufLen = r;
                }

                while (conn.BufPos < conn.BufLen)
                {
                    byte b = conn.ReadBuf[conn.BufPos++];
                    if (b == (byte)'\n')
                    {
                        if (len > 0 && lineBuf[len - 1] == (byte)'\r') len--;
                        return Encoding.ASCII.GetString(lineBuf, 0, len);
                    }
                    if (len >= maxLineBytes) return null;
                    lineBuf[len++] = b;
                }
            }
        }

        internal int IdleConnectionCount
        {
            get
            {
                int total = 0;
                lock (_poolLock)
                {
                    foreach (KeyValuePair<string, Stack<PooledConnection>> kv in _pools)
                        total += kv.Value.Count;
                }
                return total;
            }
        }

        // Uyku-uyanma veya ag adaptoru gecisinde havuzda bekleyen bayat/olu TLS soketlerini derhal temizler.
        internal void ClearIdleConnections()
        {
            var toClose = new List<PooledConnection>();
            lock (_poolLock)
            {
                foreach (KeyValuePair<string, Stack<PooledConnection>> kv in _pools)
                {
                    while (kv.Value.Count > 0)
                        toClose.Add(kv.Value.Pop());
                }
                _pools.Clear();
            }
            for (int i = 0; i < toClose.Count; i++)
                toClose[i].Dispose();
        }

        public void Dispose()
        {
            _disposed = true;
            ClearIdleConnections();
        }
    }

    // GetBestInterface/GetBestInterfaceEx ile varsayilan internet adaptorunu secen,
    // Windows 11 DoH kayitlarini okuyan ve Keep-Alive DoH + asenkron UDP/TCP iletimi yapan ust istemci.
    internal sealed class SystemDnsUpstream : IDnsUpstream, IDisposable
    {
        internal sealed class UpstreamEndpoint
        {
            public IPAddress Address;
            public int Port;
            public string InterfaceGuid;
            public DohConnectionPool.EndpointTarget Doh;
        }

        private struct DiscoveredDnsServer
        {
            public IPAddress Address;
            public string InterfaceGuid;
        }

        private const int DefaultBudgetMs = 1200;
        private const int PerHopUdpTimeoutMs = 900;
        private const int PerHopTcpTimeoutMs = 1100;
        private const int OfflineRefreshCooldownMs = 3000;

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern int GetBestInterface(uint dwDestAddr, out uint pdwBestIfIndex);

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern int GetBestInterfaceEx(byte[] pDestAddr, out uint pdwBestIfIndex);

        private readonly object _refreshGate = new object();
        private readonly DohConnectionPool _dohPool;
        private readonly RegistryKey _dohHiveRoot;
        private readonly string _dnscacheSubKey;
        private readonly bool _fixedMode;
        private volatile UpstreamEndpoint[] _endpoints;
        private int _bgRefreshActive;
        private long _lastBgRefreshTimestamp;

        internal SystemDnsUpstream()
            : this(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Services\Dnscache", null)
        {
        }

        internal SystemDnsUpstream(RegistryKey dohHiveRoot, string dnscacheSubKey,
                                   RemoteCertificateValidationCallback customCertCallback)
        {
            _dohHiveRoot = dohHiveRoot;
            _dnscacheSubKey = dnscacheSubKey;
            _dohPool = new DohConnectionPool(customCertCallback);
            _fixedMode = false;
            Refresh();
        }

        internal SystemDnsUpstream(IEnumerable<IPEndPoint> fixedEndpoints)
        {
            _dohPool = new DohConnectionPool(null);
            _fixedMode = true;
            var list = new List<UpstreamEndpoint>();
            if (fixedEndpoints != null)
            {
                foreach (IPEndPoint ep in fixedEndpoints)
                {
                    if (ep == null || !IsUsableUpstreamIp(ep.Address)) continue;
                    list.Add(new UpstreamEndpoint
                    {
                        Address = ep.Address,
                        Port = ep.Port > 0 ? ep.Port : 53
                    });
                }
            }
            _endpoints = list.ToArray();
        }

        // Test ve benchmarklarda yerel TLS 1.2 DoH sunucusuna dogrudan baglanmak icin.
        internal static SystemDnsUpstream CreateCustomDohForTesting(
            IPEndPoint dohServerEndPoint, string sniHost, string path,
            RemoteCertificateValidationCallback certCallback)
        {
            var pool = new DohConnectionPool(certCallback);
            var target = new DohConnectionPool.EndpointTarget
            {
                Address = dohServerEndPoint.Address,
                Port = dohServerEndPoint.Port,
                Host = sniHost,
                Path = string.IsNullOrEmpty(path) ? "/dns-query" : path,
                PoolKey = dohServerEndPoint.Address + ":" + dohServerEndPoint.Port + "|" + sniHost
            };
            return new SystemDnsUpstream(pool, new[]
            {
                new UpstreamEndpoint
                {
                    Address = dohServerEndPoint.Address,
                    Port = dohServerEndPoint.Port,
                    Doh = target
                }
            });
        }

        // Karisik [DoH, duz UDP] listesinde duz metne dusus (downgrade) yapilmadigini dogrulayan test fabrikasi.
        internal static SystemDnsUpstream CreateMixedDohAndUdpForTesting(
            IPEndPoint dohServerEndPoint, string sniHost, RemoteCertificateValidationCallback certCallback,
            IPEndPoint plainUdpEndPoint)
        {
            var pool = new DohConnectionPool(certCallback);
            var dohTarget = new DohConnectionPool.EndpointTarget
            {
                Address = dohServerEndPoint.Address,
                Port = dohServerEndPoint.Port,
                Host = sniHost,
                Path = "/dns-query",
                PoolKey = dohServerEndPoint.Address + ":" + dohServerEndPoint.Port + "|" + sniHost
            };
            return new SystemDnsUpstream(pool, new[]
            {
                new UpstreamEndpoint
                {
                    Address = dohServerEndPoint.Address,
                    Port = dohServerEndPoint.Port,
                    Doh = dohTarget
                },
                new UpstreamEndpoint
                {
                    Address = plainUdpEndPoint.Address,
                    Port = plainUdpEndPoint.Port,
                    Doh = null
                }
            });
        }

        private SystemDnsUpstream(DohConnectionPool customPool, UpstreamEndpoint[] fixedEps)
        {
            _dohPool = customPool;
            _fixedMode = true;
            _endpoints = fixedEps ?? new UpstreamEndpoint[0];
        }

        public string[] GetFailoverServers()
        {
            UpstreamEndpoint[] eps = _endpoints ?? new UpstreamEndpoint[0];
            var result = new List<string>(eps.Length);
            for (int i = 0; i < eps.Length; i++)
            {
                string ip = eps[i].Address.ToString();
                if (!result.Contains(ip)) result.Add(ip);
                if (result.Count >= 2) break;
            }
            return result.ToArray();
        }

        internal int IdleDohConnectionCount
        {
            get { return _dohPool == null ? 0 : _dohPool.IdleConnectionCount; }
        }

        public void Refresh()
        {
            // Ag gecisi veya uyku donusu tetiklendiginde havuzdaki bayat Keep-Alive soketlerini hemen tahliye et.
            if (_dohPool != null)
                _dohPool.ClearIdleConnections();

            if (_fixedMode) return;

            lock (_refreshGate)
            {
                try
                {
                    string appDir = AppDomain.CurrentDomain.BaseDirectory;
                    DohRegistrySnapshot snap = DohRegistrySnapshot.ReadFromRegistry(_dohHiveRoot, _dnscacheSubKey, appDir);
                    List<DiscoveredDnsServer> servers = DiscoverAdapterDnsPrioritized();
                    var list = new List<UpstreamEndpoint>(servers.Count);
                    for (int i = 0; i < servers.Count; i++)
                    {
                        DiscoveredDnsServer srv = servers[i];
                        DohConnectionPool.EndpointTarget dohTarget = ResolveDohTarget(srv.Address, srv.InterfaceGuid, snap);
                        list.Add(new UpstreamEndpoint
                        {
                            Address = srv.Address,
                            Port = 53,
                            InterfaceGuid = srv.InterfaceGuid,
                            Doh = dohTarget
                        });
                    }
                    _endpoints = list.ToArray();
                    Interlocked.Exchange(ref _lastBgRefreshTimestamp, Stopwatch.GetTimestamp());
                }
                catch
                {
                    if (_endpoints == null) _endpoints = new UpstreamEndpoint[0];
                }
            }
        }

        // Ag yokken (ust sunucu listesi bosken) UDP alim is parcacigini senkron Refresh() ile ASLA bloklama;
        // en fazla 3 saniyede bir arka plan gorevinde yenile.
        private void TriggerBackgroundRefreshThrottled()
        {
            long now = Stopwatch.GetTimestamp();
            long last = Interlocked.Read(ref _lastBgRefreshTimestamp);
            if (last != 0L)
            {
                double elapsedMs = ((now - last) * 1000.0) / Stopwatch.Frequency;
                if (elapsedMs < OfflineRefreshCooldownMs)
                    return;
            }

            if (Interlocked.CompareExchange(ref _bgRefreshActive, 1, 0) != 0)
                return;

            Interlocked.Exchange(ref _lastBgRefreshTimestamp, now);
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    Refresh();
                }
                finally
                {
                    Interlocked.Exchange(ref _bgRefreshActive, 0);
                }
            });
        }

        public int Forward(byte[] query, int queryLength, bool preferTcp, byte[] responseBuffer)
        {
            using (var cts = new CancellationTokenSource(DefaultBudgetMs))
            {
                try
                {
                    return ForwardAsync(query, queryLength, preferTcp, responseBuffer, cts.Token).GetAwaiter().GetResult();
                }
                catch
                {
                    return 0;
                }
            }
        }

        public async Task<int> ForwardAsync(
            byte[] query, int queryLength, bool preferTcp, byte[] responseBuffer, CancellationToken ct)
        {
            int questionEnd;
            if (query == null || responseBuffer == null || responseBuffer.Length < 512 ||
                !DnsWireSecurity.TryMeasureQuestionEnd(query, queryLength, out questionEnd))
                return 0;

            UpstreamEndpoint[] eps = _endpoints;
            if (eps == null || eps.Length == 0)
            {
                if (!_fixedMode)
                    TriggerBackgroundRefreshThrottled();
                return 0;
            }

            // Karisik listede (or. 1.1.1.1 DoH + 192.168.1.1 modem UDP) en az bir DoH ucu etkinse
            // gecici gecikme/hata aninda sorguyu zehirlenebilir duz metin UDP/TCP ucuna ASLA dusurme.
            bool anyDohActive = false;
            for (int i = 0; i < eps.Length; i++)
            {
                if (eps[i].Doh != null)
                {
                    anyDohActive = true;
                    break;
                }
            }

            byte origId0 = query[0];
            byte origId1 = query[1];

            for (int i = 0; i < eps.Length; i++)
            {
                if (ct.IsCancellationRequested) return 0;
                UpstreamEndpoint ep = eps[i];

                if (ep.Doh != null)
                {
                    ushort dohTx = DnsWireSecurity.NextCryptoTxId();
                    byte[] dohQuery = CloneWithTxId(query, queryLength, dohTx);
                    int dohLen = await _dohPool.PostDnsMessageAsync(
                        ep.Doh, dohQuery, queryLength, questionEnd, dohTx, responseBuffer, ct).ConfigureAwait(false);
                    if (dohLen >= questionEnd)
                    {
                        responseBuffer[0] = origId0;
                        responseBuffer[1] = origId1;
                        return dohLen;
                    }
                    continue;
                }

                // DoH etkinken duz metin modem/ISS sunucularini atla.
                if (anyDohActive)
                    continue;

                int targetPort = ep.Port > 0 ? ep.Port : 53;
                var targetEp = new IPEndPoint(ep.Address, targetPort);
                if (!preferTcp)
                {
                    int udpLen = await ForwardUdpAsync(targetEp, query, queryLength, questionEnd, origId0, origId1, responseBuffer, ct).ConfigureAwait(false);
                    if (udpLen >= questionEnd)
                    {
                        if ((responseBuffer[2] & 0x02) != 0)
                        {
                            int tcpRetry = await ForwardTcpAsync(targetEp, query, queryLength, questionEnd, origId0, origId1, responseBuffer, ct).ConfigureAwait(false);
                            if (tcpRetry >= questionEnd) return tcpRetry;
                        }
                        return udpLen;
                    }
                }

                int tcpLen = await ForwardTcpAsync(targetEp, query, queryLength, questionEnd, origId0, origId1, responseBuffer, ct).ConfigureAwait(false);
                if (tcpLen >= questionEnd) return tcpLen;
            }

            return 0;
        }

        internal static Task<int> ForwardToEndPointAsync(
            IPEndPoint upstream, byte[] query, int queryLength, bool preferTcp, byte[] responseBuffer, CancellationToken ct)
        {
            return ForwardToEndPointCoreAsync(upstream, query, queryLength, preferTcp, responseBuffer, ct);
        }

        internal static int ForwardToEndPoint(
            IPEndPoint upstream, byte[] query, int queryLength, bool preferTcp, byte[] responseBuffer)
        {
            using (var cts = new CancellationTokenSource(DefaultBudgetMs))
            {
                try
                {
                    return ForwardToEndPointCoreAsync(upstream, query, queryLength, preferTcp, responseBuffer, cts.Token)
                        .GetAwaiter().GetResult();
                }
                catch
                {
                    return 0;
                }
            }
        }

        private static async Task<int> ForwardToEndPointCoreAsync(
            IPEndPoint upstream, byte[] query, int queryLength, bool preferTcp, byte[] responseBuffer, CancellationToken ct)
        {
            int questionEnd;
            if (upstream == null || responseBuffer == null ||
                !DnsWireSecurity.TryMeasureQuestionEnd(query, queryLength, out questionEnd))
                return 0;

            byte id0 = query[0], id1 = query[1];
            if (!preferTcp)
            {
                int n = await ForwardUdpAsync(upstream, query, queryLength, questionEnd, id0, id1, responseBuffer, ct).ConfigureAwait(false);
                if (n >= questionEnd)
                {
                    if ((responseBuffer[2] & 0x02) != 0)
                    {
                        int tcpN = await ForwardTcpAsync(upstream, query, queryLength, questionEnd, id0, id1, responseBuffer, ct).ConfigureAwait(false);
                        if (tcpN >= questionEnd) return tcpN;
                    }
                    return n;
                }
            }
            return await ForwardTcpAsync(upstream, query, queryLength, questionEnd, id0, id1, responseBuffer, ct).ConfigureAwait(false);
        }

        private static byte[] CloneWithTxId(byte[] query, int length, ushort txId)
        {
            byte[] copy = new byte[length];
            Buffer.BlockCopy(query, 0, copy, 0, length);
            copy[0] = (byte)(txId >> 8);
            copy[1] = (byte)txId;
            return copy;
        }

        private static async Task<int> ForwardUdpAsync(
            IPEndPoint target, byte[] query, int queryLength, int questionEnd,
            byte origId0, byte origId1, byte[] responseBuffer, CancellationToken outerCt)
        {
            ushort txId = DnsWireSecurity.NextCryptoTxId();
            byte[] packet = CloneWithTxId(query, queryLength, txId);

            using (var hopCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt))
            {
                hopCts.CancelAfter(PerHopUdpTimeoutMs);
                Socket sock = null;
                try
                {
                    // Windows WinNAT / Hyper-V dislanan efemer UDP port araligina (WSAEACCES / WSAEINVAL) denk gelinirse
                    // ikinci efemer portla aninda yeniden baglan.
                    for (int bindTry = 0; bindTry < 3; bindTry++)
                    {
                        sock = new Socket(target.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                        Win32HandleIsolation.DisableInheritance(sock);
                        try
                        {
                            sock.Connect(target);
                            break;
                        }
                        catch (SocketException se)
                        {
                            try { sock.Close(); } catch { }
                            sock = null;
                            if (bindTry == 2 ||
                                (se.SocketErrorCode != SocketError.AccessDenied &&
                                 se.SocketErrorCode != SocketError.InvalidArgument &&
                                 se.SocketErrorCode != SocketError.AddressAlreadyInUse))
                            {
                                return 0;
                            }
                        }
                    }

                    if (sock == null) return 0;
                    Socket activeSock = sock;
                    using (hopCts.Token.Register(delegate { try { activeSock.Close(); } catch { } }))
                    {
                        await SendSocketAsync(activeSock, packet, 0, queryLength).ConfigureAwait(false);
                        int maxRead = Math.Min(responseBuffer.Length, 4096);
                        int n = await ReceiveSocketAsync(activeSock, responseBuffer, 0, maxRead).ConfigureAwait(false);
                        if (!DnsWireSecurity.VerifyResponseMatchesQuery(packet, questionEnd, txId, responseBuffer, n))
                            return 0;

                        responseBuffer[0] = origId0;
                        responseBuffer[1] = origId1;
                        return n;
                    }
                }
                catch
                {
                    return 0;
                }
                finally
                {
                    if (sock != null)
                    {
                        try { sock.Close(); } catch { }
                    }
                }
            }
        }

        private static async Task<int> ForwardTcpAsync(
            IPEndPoint target, byte[] query, int queryLength, int questionEnd,
            byte origId0, byte origId1, byte[] responseBuffer, CancellationToken outerCt)
        {
            ushort txId = DnsWireSecurity.NextCryptoTxId();
            byte[] frame = new byte[2 + queryLength];
            frame[0] = (byte)(queryLength >> 8);
            frame[1] = (byte)queryLength;
            Buffer.BlockCopy(query, 0, frame, 2, queryLength);
            frame[2] = (byte)(txId >> 8);
            frame[3] = (byte)txId;

            byte[] sentQuestionCopy = new byte[questionEnd];
            Buffer.BlockCopy(frame, 2, sentQuestionCopy, 0, questionEnd);

            using (var hopCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt))
            using (var sock = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp))
            {
                Win32HandleIsolation.DisableInheritance(sock);
                hopCts.CancelAfter(PerHopTcpTimeoutMs);
                sock.NoDelay = true;
                try
                {
                    using (hopCts.Token.Register(delegate { try { sock.Close(); } catch { } }))
                    {
                        await Task.Factory.FromAsync(sock.BeginConnect, sock.EndConnect, target, null).ConfigureAwait(false);
                        using (var stream = new NetworkStream(sock, false))
                        {
                            await stream.WriteAsync(frame, 0, frame.Length, hopCts.Token).ConfigureAwait(false);
                            byte[] prefix = new byte[2];
                            if (!await ReadExactStreamAsync(stream, prefix, 2, hopCts.Token).ConfigureAwait(false))
                                return 0;

                            int respLen = (prefix[0] << 8) | prefix[1];
                            if (respLen < questionEnd || respLen > responseBuffer.Length)
                                return 0;

                            if (!await ReadExactStreamAsync(stream, responseBuffer, respLen, hopCts.Token).ConfigureAwait(false))
                                return 0;

                            if (!DnsWireSecurity.VerifyResponseMatchesQuery(sentQuestionCopy, questionEnd, txId, responseBuffer, respLen))
                                return 0;

                            responseBuffer[0] = origId0;
                            responseBuffer[1] = origId1;
                            return respLen;
                        }
                    }
                }
                catch
                {
                    return 0;
                }
            }
        }

        private static Task<int> SendSocketAsync(Socket sock, byte[] buf, int offset, int size)
        {
            return Task<int>.Factory.FromAsync(
                delegate(AsyncCallback cb, object state) { return sock.BeginSend(buf, offset, size, SocketFlags.None, cb, state); },
                sock.EndSend,
                null);
        }

        private static Task<int> ReceiveSocketAsync(Socket sock, byte[] buf, int offset, int size)
        {
            return Task<int>.Factory.FromAsync(
                delegate(AsyncCallback cb, object state) { return sock.BeginReceive(buf, offset, size, SocketFlags.None, cb, state); },
                sock.EndReceive,
                null);
        }

        private static async Task<bool> ReadExactStreamAsync(Stream stream, byte[] buf, int count, CancellationToken ct)
        {
            int pos = 0;
            while (pos < count)
            {
                int r = await stream.ReadAsync(buf, pos, count - pos, ct).ConfigureAwait(false);
                if (r <= 0) return false;
                pos += r;
            }
            return true;
        }

        internal static bool IsUsableUpstreamIp(IPAddress ip)
        {
            if (ip == null) return false;
            if (IPAddress.IsLoopback(ip)) return false;
            if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.None) ||
                ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.IPv6None))
                return false;

            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] b = ip.GetAddressBytes();
                if (b[0] == 0 || b[0] == 127 || b[0] >= 224) return false;
                return true;
            }
            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (ip.IsIPv6Multicast || ip.IsIPv6SiteLocal) return false;
                byte[] b = ip.GetAddressBytes();
                if (b[0] == 0xfe && (b[1] & 0xc0) == 0xc0) return false;
                if (ip.IsIPv6LinkLocal && ip.ScopeId == 0) return false;
                return true;
            }
            return false;
        }

        // Ozel / yerel ag / modem IP kontrolu (RFC 1918, RFC 3927, RFC 6598, RFC 4193 ULA, fe80:: link-local).
        // adblock.conf icinde ozel doh_template tanimli olsa bile bu adreslere ASLA uygulanmaz.
        internal static bool IsPrivateOrLocalAddress(IPAddress ip)
        {
            if (ip == null || IPAddress.IsLoopback(ip)) return true;

            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] b = ip.GetAddressBytes();
                if (b[0] == 10) return true;                                  // 10.0.0.0/8
                if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;     // 172.16.0.0/12
                if (b[0] == 192 && b[1] == 168) return true;                  // 192.168.0.0/16
                if (b[0] == 169 && b[1] == 254) return true;                  // 169.254.0.0/16
                if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return true;    // 100.64.0.0/10
                if (b[0] == 127 || b[0] == 0 || b[0] >= 224) return true;
                return false;
            }

            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast)
                    return true;
                byte[] b = ip.GetAddressBytes();
                if ((b[0] & 0xfe) == 0xfc) return true;                       // fc00::/7 (ULA)
                if (b[0] == 0xfe && (b[1] & 0xc0) == 0x80) return true;       // fe80::/10
                if (b[0] == 0xfe && (b[1] & 0xc0) == 0xc0) return true;       // fec0::/10
                return false;
            }

            return true;
        }

        // iphlpapi.dll GetBestInterface / GetBestInterfaceEx ile gercek varsayilan internet rotasini onceliklendirir.
        private static List<DiscoveredDnsServer> DiscoverAdapterDnsPrioritized()
        {
            int bestIfV4 = TryGetBestIpv4InterfaceIndex();
            int bestIfV6 = TryGetBestIpv6InterfaceIndex();

            var bestRouteServers = new List<DiscoveredDnsServer>();
            var physicalGatewayServers = new List<DiscoveredDnsServer>();
            var otherGatewayServers = new List<DiscoveredDnsServer>();
            var fallbackServers = new List<DiscoveredDnsServer>();

            NetworkInterface[] nics = NetworkInterface.GetAllNetworkInterfaces();
            for (int i = 0; i < nics.Length; i++)
            {
                NetworkInterface nic = nics[i];
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                IPInterfaceProperties props;
                try { props = nic.GetIPProperties(); }
                catch { continue; }
                if (props == null) continue;

                int ifV4 = -1;
                int ifV6 = -1;
                try
                {
                    IPv4InterfaceProperties p4 = props.GetIPv4Properties();
                    if (p4 != null) ifV4 = p4.Index;
                }
                catch { }
                try
                {
                    IPv6InterfaceProperties p6 = props.GetIPv6Properties();
                    if (p6 != null) ifV6 = p6.Index;
                }
                catch { }

                bool isBestRoute = (bestIfV4 > 0 && ifV4 == bestIfV4) ||
                                   (bestIfV6 > 0 && ifV6 == bestIfV6);

                bool hasGateway = false;
                foreach (GatewayIPAddressInformation gw in props.GatewayAddresses)
                {
                    if (gw != null && gw.Address != null &&
                        !gw.Address.Equals(IPAddress.Any) && !gw.Address.Equals(IPAddress.IPv6Any))
                    {
                        hasGateway = true;
                        break;
                    }
                }

                bool isVirtualSwitch = IsLikelyVirtualSwitch(nic);
                List<DiscoveredDnsServer> targetList;
                if (isBestRoute) targetList = bestRouteServers;
                else if (hasGateway && !isVirtualSwitch) targetList = physicalGatewayServers;
                else if (hasGateway) targetList = otherGatewayServers;
                else targetList = fallbackServers;

                string ifGuid = nic.Id;
                foreach (IPAddress dns in props.DnsAddresses)
                {
                    if (!IsUsableUpstreamIp(dns)) continue;
                    AddUniqueServer(targetList, dns, ifGuid);
                }
            }

            if (bestRouteServers.Count > 0) return bestRouteServers;
            if (physicalGatewayServers.Count > 0) return physicalGatewayServers;
            if (otherGatewayServers.Count > 0) return otherGatewayServers;
            return fallbackServers;
        }

        private static int TryGetBestIpv4InterfaceIndex()
        {
            try
            {
                uint idx;
                // 1.1.1.1 = 0x01010101
                if (GetBestInterface(0x01010101u, out idx) == 0 && idx > 0)
                    return (int)idx;
                if (GetBestInterface(0x08080808u, out idx) == 0 && idx > 0)
                    return (int)idx;
            }
            catch { }
            return -1;
        }

        private static int TryGetBestIpv6InterfaceIndex()
        {
            if (!Socket.OSSupportsIPv6) return -1;
            try
            {
                // SOCKADDR_IN6 (28 bayt): sin6_family = AF_INET6 (23), hedef 2606:4700:4700::1111
                byte[] sa6 = new byte[28];
                sa6[0] = 23;
                sa6[1] = 0;
                byte[] ipBytes = IPAddress.Parse("2606:4700:4700::1111").GetAddressBytes();
                Buffer.BlockCopy(ipBytes, 0, sa6, 8, 16);

                uint idx;
                if (GetBestInterfaceEx(sa6, out idx) == 0 && idx > 0)
                    return (int)idx;
            }
            catch { }
            return -1;
        }

        private static bool IsLikelyVirtualSwitch(NetworkInterface nic)
        {
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) return true;
            string combined = ((nic.Name ?? string.Empty) + " " + (nic.Description ?? string.Empty)).ToLowerInvariant();
            return combined.Contains("vethernet") ||
                   combined.Contains("wsl") ||
                   combined.Contains("hyper-v") ||
                   combined.Contains("virtualbox") ||
                   combined.Contains("vmware");
        }

        private static void AddUniqueServer(List<DiscoveredDnsServer> list, IPAddress ip, string guid)
        {
            for (int i = 0; i < list.Count; i++)
                if (list[i].Address.Equals(ip)) return;
            list.Add(new DiscoveredDnsServer { Address = ip, InterfaceGuid = guid });
        }

        internal static string GetWellKnownDohTemplate(string ipText)
        {
            string canon = DohRegistrySnapshot.CanonicalIpKey(ipText);
            if (canon == "1.1.1.1" || canon == "1.0.0.1" ||
                canon == "2606:4700:4700::1111" || canon == "2606:4700:4700::1001")
            {
                return "https://cloudflare-dns.com/dns-query";
            }
            if (canon == "8.8.8.8" || canon == "8.8.4.4" ||
                canon == "2001:4860:4860::8888" || canon == "2001:4860:4860::8844")
            {
                return "https://dns.google/dns-query";
            }
            if (canon == "9.9.9.9" || canon == "149.112.112.112" ||
                canon == "2620:fe::fe" || canon == "2620:fe::9")
            {
                return "https://dns.quad9.net/dns-query";
            }
            if (canon == "94.140.14.14" || canon == "94.140.15.15" ||
                canon == "2a10:50c0::ad1:ff" || canon == "2a10:50c0::ad2:ff")
            {
                return "https://dns.adguard-dns.com/dns-query";
            }
            return null;
        }

        // Arayuzde (DohInterfaceSettings) veya adblock.conf icinde DoH etkinse sablonu cozer;
        // ancak adblock.conf ozel doh_template degerini 192.168.x.x / 10.x.x.x / 172.16-31.x.x / fe80:: / fc00::/7 yerel modem IP'lerine ASLA uygulamaz.
        internal static DohConnectionPool.EndpointTarget ResolveDohTarget(
            IPAddress ip, string interfaceGuid, DohRegistrySnapshot snap)
        {
            if (ip == null || snap == null) return null;

            bool isPrivateOrLocal = IsPrivateOrLocalAddress(ip);
            bool activeInRegistry = snap.IsDohActive(interfaceGuid, ip);
            bool activeFromConfig = !isPrivateOrLocal && snap.ForceDohFromConfig;

            if (!activeInRegistry && !activeFromConfig)
                return null;

            string template = null;
            if (!isPrivateOrLocal && !string.IsNullOrEmpty(snap.CustomConfigTemplate))
                template = snap.CustomConfigTemplate;
            if (string.IsNullOrEmpty(template))
                template = snap.GetTemplate(ip);
            if (string.IsNullOrEmpty(template))
                template = GetWellKnownDohTemplate(ip.ToString());

            if (string.IsNullOrEmpty(template))
                return null;

            int brace = template.IndexOf('{');
            if (brace > 0) template = template.Substring(0, brace);

            Uri uri;
            if (!Uri.TryCreate(template.Trim(), UriKind.Absolute, out uri) ||
                !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrEmpty(uri.Host))
            {
                return null;
            }

            int port = uri.IsDefaultPort || uri.Port <= 0 ? 443 : uri.Port;
            string path = string.IsNullOrEmpty(uri.PathAndQuery) ? "/dns-query" : uri.PathAndQuery;

            return new DohConnectionPool.EndpointTarget
            {
                Address = ip,
                Port = port,
                Host = uri.Host,
                Path = path,
                PoolKey = ip + ":" + port.ToString(CultureInfo.InvariantCulture) + "|" + uri.Host
            };
        }

        public void Dispose()
        {
            _dohPool.Dispose();
        }
    }
}
