using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Management;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Etodpx.AdBlock;
using Etodpx.TestSupport;

namespace Etodpx.Test
{
    internal static class TestPhase2
    {
        private static int _passed;

        private static void Check(bool ok, string name)
        {
            if (!ok) throw new Exception("BAŞARISIZ: " + name);
            Console.WriteLine("  [OK] " + name);
            _passed++;
        }

        private static void Throws<T>(Action action, string name) where T : Exception
        {
            try { action(); }
            catch (T) { Check(true, name); return; }
            throw new Exception("HATA BEKLENİYORDU (" + typeof(T).Name + "): " + name);
        }

        // Yerel sahte otoriter ust DNS sunucusu (IPv4/IPv6 UDP + TCP, buyuk yanitlarda TC=1 -> TCP gecisi).
        private sealed class MockUpstreamServer : IDisposable
        {
            private readonly Socket _udp;
            private readonly Socket _tcp;
            private readonly Thread _udpThread;
            private readonly Thread _tcpThread;
            private volatile bool _stopped;
            internal int UdpQueries;
            internal int TcpQueries;
            internal int Port { get; private set; }
            internal IPEndPoint EndPoint { get; private set; }

            internal MockUpstreamServer(IPAddress bindAddress)
            {
                _udp = new Socket(bindAddress.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                _udp.Bind(new IPEndPoint(bindAddress, 0));
                Port = ((IPEndPoint)_udp.LocalEndPoint).Port;
                EndPoint = new IPEndPoint(bindAddress, Port);

                _tcp = new Socket(bindAddress.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                _tcp.Bind(new IPEndPoint(bindAddress, Port));
                _tcp.Listen(32);

                _udpThread = new Thread(RunUdp) { IsBackground = true };
                _tcpThread = new Thread(RunTcp) { IsBackground = true };
                _udpThread.Start();
                _tcpThread.Start();
            }

            private void RunUdp()
            {
                byte[] buf = new byte[4096];
                EndPoint any = new IPEndPoint(_udp.AddressFamily == AddressFamily.InterNetworkV6
                    ? IPAddress.IPv6Any : IPAddress.Any, 0);
                while (!_stopped)
                {
                    try
                    {
                        EndPoint remote = any;
                        int n = _udp.ReceiveFrom(buf, 0, buf.Length, SocketFlags.None, ref remote);
                        if (n < 17) continue;
                        Interlocked.Increment(ref UdpQueries);
                        byte[] resp = BuildAnswer(buf, n, false);
                        _udp.SendTo(resp, 0, resp.Length, SocketFlags.None, remote);
                    }
                    catch { if (_stopped) return; }
                }
            }

            private void RunTcp()
            {
                while (!_stopped)
                {
                    Socket client;
                    try { client = _tcp.Accept(); }
                    catch { if (_stopped) return; continue; }

                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        using (client)
                        {
                            try
                            {
                                client.ReceiveTimeout = 2000;
                                client.SendTimeout = 2000;
                                using (var ns = new NetworkStream(client))
                                {
                                    int hi = ns.ReadByte();
                                    int lo = ns.ReadByte();
                                    if (hi < 0 || lo < 0) return;
                                    int len = (hi << 8) | lo;
                                    byte[] q = new byte[len];
                                    int pos = 0;
                                    while (pos < len)
                                    {
                                        int r = ns.Read(q, pos, len - pos);
                                        if (r <= 0) return;
                                        pos += r;
                                    }
                                    Interlocked.Increment(ref TcpQueries);
                                    byte[] resp = BuildAnswer(q, len, true);
                                    ns.WriteByte((byte)(resp.Length >> 8));
                                    ns.WriteByte((byte)resp.Length);
                                    ns.Write(resp, 0, resp.Length);
                                }
                            }
                            catch { }
                        }
                    });
                }
            }

            private static byte[] BuildAnswer(byte[] query, int n, bool isTcp)
            {
                int pos = 12;
                var sb = new StringBuilder();
                while (pos < n && query[pos] != 0)
                {
                    int len = query[pos++];
                    if (sb.Length > 0) sb.Append('.');
                    sb.Append(Encoding.ASCII.GetString(query, pos, len));
                    pos += len;
                }
                int qEnd = pos + 5;
                int qtype = (query[pos + 1] << 8) | query[pos + 2];
                string qname = sb.ToString().ToLowerInvariant();

                if (!isTcp && qname == "bigtxt.example.com")
                {
                    byte[] trunc = new byte[qEnd];
                    Buffer.BlockCopy(query, 0, trunc, 0, qEnd);
                    trunc[2] = (byte)(0x82 | (query[2] & 0x01));
                    trunc[3] = 0x80;
                    trunc[6] = trunc[7] = 0;
                    trunc[8] = trunc[9] = 0;
                    trunc[10] = trunc[11] = 0;
                    return trunc;
                }

                using (var ms = new MemoryStream())
                {
                    ms.Write(query, 0, qEnd);
                    byte[] hdr = ms.ToArray();
                    ms.Position = 0;
                    hdr[2] = (byte)(0x80 | (query[2] & 0x01));
                    hdr[3] = 0x80;
                    hdr[6] = 0; hdr[7] = 1;
                    hdr[8] = hdr[9] = 0;
                    hdr[10] = hdr[11] = 0;
                    ms.Write(hdr, 0, hdr.Length);

                    ms.WriteByte(0xC0); ms.WriteByte(0x0C);
                    ms.WriteByte((byte)(qtype >> 8)); ms.WriteByte((byte)qtype);
                    ms.WriteByte(0); ms.WriteByte(1);
                    ms.WriteByte(0); ms.WriteByte(0); ms.WriteByte(0); ms.WriteByte(60);

                    if (qtype == 28)
                    {
                        byte[] v6 = IPAddress.Parse("2606:2800:220:1:248:1893:25c8:1946").GetAddressBytes();
                        ms.WriteByte(0); ms.WriteByte(16);
                        ms.Write(v6, 0, 16);
                    }
                    else if (qtype == 16 && qname == "bigtxt.example.com")
                    {
                        ms.WriteByte(0x02); ms.WriteByte(0x5B);
                        byte[] chunk = Encoding.ASCII.GetBytes(new string('T', 200));
                        for (int k = 0; k < 3; k++)
                        {
                            ms.WriteByte(200);
                            ms.Write(chunk, 0, 200);
                        }
                    }
                    else
                    {
                        ms.WriteByte(0); ms.WriteByte(4);
                        ms.Write(new byte[] { 93, 184, 216, 34 }, 0, 4);
                    }

                    return ms.ToArray();
                }
            }

            public void Dispose()
            {
                _stopped = true;
                try { _udp.Close(); } catch { }
                try { _tcp.Close(); } catch { }
                _udpThread.Join(1000);
                _tcpThread.Join(1000);
            }
        }

        private sealed class LoopbackMockUpstream : IDnsUpstream
        {
            public IPEndPoint Target;
            public string[] Failovers = new[] { "1.1.1.1" };
            public int RefreshCalls;

            public int Forward(byte[] query, int queryLength, bool preferTcp, byte[] responseBuffer)
            {
                return SystemDnsUpstream.ForwardToEndPoint(Target, query, queryLength, preferTcp, responseBuffer);
            }

            public Task<int> ForwardAsync(byte[] query, int queryLength, bool preferTcp, byte[] responseBuffer, CancellationToken ct)
            {
                return SystemDnsUpstream.ForwardToEndPointAsync(Target, query, queryLength, preferTcp, responseBuffer, ct);
            }

            public string[] GetFailoverServers() { return Failovers; }
            public void Refresh() { Interlocked.Increment(ref RefreshCalls); }
        }

        private sealed class MockReliabilityPolicy : IDnsReliabilityPolicy
        {
            public bool Applied;
            public bool FailApply;
            public bool FailRestore;
            public DnsPolicyHealth Health = DnsPolicyHealth.Healthy;
            public string[] LastFailovers;
            public int ApplyCalls;
            public int RestoreCalls;

            public void Apply(DomainRules rules)
            {
                ApplyCatchAll(null, rules);
            }

            public void ApplyCatchAll(string[] failoverServers, DomainRules rulesForLegacyFallback)
            {
                ApplyCalls++;
                LastFailovers = failoverServers;
                Applied = true;
                if (FailApply) throw new IOException("Simüle ilke yazma hatası.");
            }

            public void Restore()
            {
                RestoreCalls++;
                if (FailRestore) throw new IOException("Simüle geri alma hatası.");
                Applied = false;
            }

            public DnsPolicyHealth CheckHealth()
            {
                return Health;
            }
        }

        private sealed class MockFetcher : IBlocklistFetcher
        {
            public Func<string, Stream, long, long> Handler;
            public long Download(string url, Stream destination, long maxBytes)
            {
                return Handler(url, destination, maxBytes);
            }
        }

        private static IEnumerable<string> GenerateDomains(int count)
        {
            for (int i = 0; i < count; i++)
            {
                yield return "ad-" + i.ToString(CultureInfo.InvariantCulture) +
                             ".shard" + (i & 255).ToString(CultureInfo.InvariantCulture) +
                             ".blocktest.net";
            }
        }

        private static byte[] BuildQuery(ushort txId, string domain, ushort qtype)
        {
            using (var ms = new MemoryStream())
            {
                byte[] head =
                {
                    (byte)(txId >> 8), (byte)txId,
                    0x01, 0x00,
                    0x00, 0x01,
                    0x00, 0x00,
                    0x00, 0x00,
                    0x00, 0x00
                };
                ms.Write(head, 0, head.Length);
                foreach (string label in domain.Split('.'))
                {
                    byte[] lb = Encoding.UTF8.GetBytes(label);
                    ms.WriteByte((byte)lb.Length);
                    ms.Write(lb, 0, lb.Length);
                }
                ms.WriteByte(0);
                ms.WriteByte((byte)(qtype >> 8));
                ms.WriteByte((byte)qtype);
                ms.WriteByte(0);
                ms.WriteByte(1);
                return ms.ToArray();
            }
        }

        private static byte[] SendDns(IPEndPoint ep, bool tcp, byte[] packet)
        {
            if (!tcp)
            {
                using (var udp = new UdpClient(ep.AddressFamily))
                {
                    udp.Client.ReceiveTimeout = 3000;
                    udp.Connect(ep);
                    udp.Send(packet, packet.Length);
                    IPEndPoint from = ep;
                    return udp.Receive(ref from);
                }
            }
            using (var client = new TcpClient(ep.AddressFamily))
            {
                client.ReceiveTimeout = 3000;
                client.SendTimeout = 3000;
                client.Connect(ep);
                using (NetworkStream ns = client.GetStream())
                {
                    ns.WriteByte((byte)(packet.Length >> 8));
                    ns.WriteByte((byte)packet.Length);
                    ns.Write(packet, 0, packet.Length);
                    int hi = ns.ReadByte();
                    int lo = ns.ReadByte();
                    if (hi < 0 || lo < 0) throw new EndOfStreamException();
                    int len = (hi << 8) | lo;
                    byte[] res = new byte[len];
                    int pos = 0;
                    while (pos < len)
                    {
                        int r = ns.Read(res, pos, len - pos);
                        if (r <= 0) throw new EndOfStreamException();
                        pos += r;
                    }
                    return res;
                }
            }
        }

        private static void TestScale100kAnd500k()
        {
            Console.WriteLine("\n--- 1. 100.000 ve 500.000 Kural Yükleme ve Sınır Testleri ---");

            var rules100k = new DomainRules(GenerateDomains(100000));
            Check(rules100k.BlockCount == 100000, "100.000 benzersiz alan adı eksiksiz yüklendi");
            Check(rules100k.Blocks("ad-0.shard0.blocktest.net") &&
                  rules100k.Blocks("deep.sub.ad-99999.shard159.blocktest.net"),
                  "100.000 listede ilk/son ve derin alt alan eşleşmesi");
            Check(!rules100k.Blocks("ad-100000.shard160.blocktest.net") &&
                  !rules100k.Blocks("notad-0.shard0.blocktest.net"),
                  "100.000 listede benzer ad yanlış pozitif üretmiyor");

            var rules500k = new DomainRules(GenerateDomains(500000));
            Check(rules500k.BlockCount == 500000, "500.000 kurallık stres listesi yüklendi");
            for (int i = 0; i < 500000; i += 25000)
            {
                string d = "ad-" + i + ".shard" + (i & 255) + ".blocktest.net";
                if (!rules500k.Blocks(d) || !rules500k.Blocks("cdn." + d))
                    throw new Exception("500k örneklem kaçırıldı: " + d);
            }
            Check(true, "500.000 listede örneklem doğrulaması (%100 isabet)");

            Throws<InvalidDataException>(
                () => new DomainRules(GenerateDomains(1001), 1000),
                "Üst kural sınırı (maxRules) aşımı güvenle reddedildi");
        }

        private static void TestNormalizationIdnFormatsAndBoundaries()
        {
            Console.WriteLine("\n--- 2. IDN/Punycode, Çoklu Biçim, İzin Listesi ve Sınır Ayrımı ---");

            var lines = new[]
            {
                "! Title: HaGeZi & AdGuard uyumlu başlık yorumu",
                "# Standart yorum",
                "ads.example.com",
                "ADS.EXAMPLE.COM", // tekrar
                "sub.ads.example.com", // ust alan tarafindan budanacak
                "!safe.ads.example.com",
                "||abp-tracker.net^",
                "||abp-prio.net^$important",
                "@@||ok.abp-tracker.net^",
                "0.0.0.0 hosts-ad.org # satir sonu yorumu",
                "127.0.0.1 localhost",
                "::1 localhost",
                "*.wild-ad.io",
                ".dot-ad.io",
                "_telemetry.ads-under.com",
                "||_adserver.under-abp.net^",
                "!_allowed._telemetry.ads-under.com",
                "reklam.örnek.tr",
                "xn--bcher-kva.reklam.de",
                "!izinli.reklam.örnek.tr",
                "hatali..satir.com",
                "192.168.1.1",
                "||desteklenmeyen.com/yol^",
                "||regex.com^$badmodifier",
                "xn--.gecersiz-punycode.com",
                "gecersiz.__"
            };

            var rules = new DomainRules(lines);
            Check(rules.DuplicateCount == 1, "Tekrarlanan kurallar sayıldı ve tekilleştirildi");
            Check(rules.InvalidCount == 6, "Hatalı kurallar çökmeden güvenle atlandı");

            Check(rules.Blocks("ads.example.com") && rules.Blocks("m.BnR.aDs.ExAmPlE.cOm."),
                "Büyük/küçük harf ve kök nokta normalizasyonu");
            Check(!rules.Blocks("myads.example.com") && !rules.Blocks("ads.example.com.tr") &&
                  !rules.Blocks("example.com"),
                "Alt alan adı ve benzer alan adı (nokta sınırı) ayrımı");
            Check(!rules.Blocks("safe.ads.example.com") && !rules.Blocks("img.safe.ads.example.com"),
                "Kişisel izin listesi alt dallarıyla birlikte öncelikli");
            Check(rules.Blocks("x.abp-tracker.net") && rules.Blocks("abp-prio.net") &&
                  !rules.Blocks("ok.abp-tracker.net"),
                "AdBlock (|| ve @@||) sözdizimi desteği");
            Check(rules.Blocks("hosts-ad.org") && !rules.Blocks("localhost"),
                "Hosts biçimi desteği ve localhost koruması");
            Check(rules.Blocks("a.wild-ad.io") && rules.Blocks("b.dot-ad.io"),
                "Wildcard (*. ve .) biçimi desteği");
            Check(rules.Blocks("_telemetry.ads-under.com") &&
                  rules.Blocks("edge._telemetry.ads-under.com") &&
                  rules.Blocks("v1._adserver.under-abp.net") &&
                  !rules.Blocks("_allowed._telemetry.ads-under.com"),
                  "Alt çizgili (_) alan adları ve izin istisnası doğru işleniyor");

            Check(rules.Blocks("reklam.örnek.tr") &&
                  rules.Blocks("alt.REKLAM.XN--RNEK-4QA.TR") &&
                  rules.Blocks("cdn.bücher.reklam.de"),
                  "IDN Unicode <-> Punycode çift yönlü eşleşme");
            Check(!rules.Blocks("izinli.reklam.örnek.tr") &&
                  !rules.Blocks("izinli.reklam.xn--rnek-4qa.tr"),
                  "IDN izin kuralı hem Unicode hem Punycode sorguyu koruyor");
        }

        private static void TestLiveDnsForwardingUdpTcpIpv4Ipv6()
        {
            Console.WriteLine("\n--- 3. Normal/Engelli/İzinli DNS, UDP/TCP ve IPv4/IPv6 ---");

            var rules = new DomainRules(new[]
            {
                "doubleclick.net",
                "_telemetry.tracker.test",
                "reklam.örnek.tr",
                "!allow.doubleclick.net"
            });

            foreach (IPAddress loop in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
            {
                if (loop.AddressFamily == AddressFamily.InterNetworkV6 && !Socket.OSSupportsIPv6)
                    continue;

                string tag = loop.AddressFamily == AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4";
                using (var upstreamSrv = new MockUpstreamServer(loop))
                {
                    var upstreamClient = new LoopbackMockUpstream { Target = upstreamSrv.EndPoint };
                    using (var sink = new DnsSink(rules, loop, 0, upstreamClient))
                    {
                        var sinkEp = new IPEndPoint(loop, sink.Port);

                        foreach (bool tcp in new[] { false, true })
                        {
                            string proto = tag + (tcp ? " TCP" : " UDP");

                            byte[] normalA = SendDns(sinkEp, tcp, BuildQuery(0x1234, "discord.com", 1));
                            Check(normalA[0] == 0x12 && normalA[1] == 0x34 &&
                                  (normalA[3] & 0x0F) == 0 && normalA[7] == 1 &&
                                  normalA[normalA.Length - 4] == 93 && normalA[normalA.Length - 1] == 34,
                                  proto + " normal A sorgusu üst sunucudan çözüldü");

                            byte[] normalAAAA = SendDns(sinkEp, tcp, BuildQuery(0x5678, "discord.com", 28));
                            Check(normalAAAA[0] == 0x56 && normalAAAA[1] == 0x78 &&
                                  (normalAAAA[3] & 0x0F) == 0 && normalAAAA[7] == 1 &&
                                  normalAAAA.Length >= 40,
                                  proto + " normal AAAA (IPv6 kaydı) sorgusu çözüldü");

                            int beforeUp = upstreamSrv.UdpQueries + upstreamSrv.TcpQueries;
                            byte[] blocked = SendDns(sinkEp, tcp, BuildQuery(0x9ABC, "pixel.DoubleClick.net", 1));
                            byte[] underBlocked = SendDns(sinkEp, tcp, BuildQuery(0x9ABD, "sub._telemetry.tracker.test", 1));
                            int afterUp = upstreamSrv.UdpQueries + upstreamSrv.TcpQueries;
                            Check(blocked[0] == 0x9A && blocked[1] == 0xBC &&
                                  (blocked[3] & 0x0F) == 3 && (underBlocked[3] & 0x0F) == 3 &&
                                  beforeUp == afterUp,
                                  proto + " engellenen sorgular (_ dahil) NXDOMAIN aldı ve dışarı sızmadı");

                            byte[] allowedSub = SendDns(sinkEp, tcp, BuildQuery(0xCAFE, "cdn.allow.doubleclick.net", 1));
                            Check((allowedSub[3] & 0x0F) == 0 && allowedSub[7] == 1,
                                proto + " izin listesindeki alt alan adı üst sunucudan çözüldü");

                            byte[] punyBlocked = SendDns(sinkEp, tcp, BuildQuery(0xBEEF, "tracker.reklam.xn--rnek-4qa.tr", 28));
                            Check((punyBlocked[3] & 0x0F) == 3, proto + " Punycode IDN sorgusu engellendi");
                        }

                        byte[] bigTxt = SendDns(sinkEp, false, BuildQuery(0x7777, "bigtxt.example.com", 16));
                        Check((bigTxt[3] & 0x0F) == 0 && (bigTxt[2] & 0x02) == 0 && bigTxt.Length > 600,
                            tag + " büyük DNS yanıtında TC=1 -> otomatik TCP tamamlanması");
                    }
                }
            }
        }

        private static void TestConcurrentQueriesAndHotReload()
        {
            Console.WriteLine("\n--- 4. Eşzamanlı Sorgular ve Canlı Kural Değişimi (Hot-Swap) ---");

            var initialRules = new DomainRules(GenerateDomains(50000));
            using (var upstreamSrv = new MockUpstreamServer(IPAddress.Loopback))
            {
                var upstream = new LoopbackMockUpstream { Target = upstreamSrv.EndPoint };
                using (var sink = new DnsSink(initialRules, IPAddress.Loopback, 0, upstream))
                {
                    var ep = new IPEndPoint(IPAddress.Loopback, sink.Port);
                    int workers = 16;
                    int perWorker = 80;
                    int errors = 0;
                    var done = new ManualResetEvent(false);
                    int remaining = workers;

                    for (int w = 0; w < workers; w++)
                    {
                        int workerId = w;
                        ThreadPool.QueueUserWorkItem(delegate
                        {
                            try
                            {
                                for (int i = 0; i < perWorker; i++)
                                {
                                    bool useTcp = (i % 8) == 0;
                                    bool expectBlock = (i % 2) == 0;
                                    ushort tx = (ushort)((workerId << 10) ^ (i + 1));
                                    string host = expectBlock
                                        ? "sub.ad-" + ((workerId * 100 + i) % 10000) + ".shard" + (((workerId * 100 + i) % 10000) & 255) + ".blocktest.net"
                                        : "clean-" + i + ".example.org";

                                    byte[] rep = SendDns(ep, useTcp, BuildQuery(tx, host, (ushort)((i % 3 == 0) ? 28 : 1)));
                                    ushort gotTx = (ushort)((rep[0] << 8) | rep[1]);
                                    int rcode = rep[3] & 0x0F;
                                    if (gotTx != tx || rcode != (expectBlock ? 3 : 0))
                                        Interlocked.Increment(ref errors);
                                }
                            }
                            catch
                            {
                                Interlocked.Increment(ref errors);
                            }
                            finally
                            {
                                if (Interlocked.Decrement(ref remaining) == 0) done.Set();
                            }
                        });
                    }

                    Thread.Sleep(25);
                    sink.UpdateRules(new DomainRules(GenerateDomains(60000)));

                    Check(done.WaitOne(15000), "1.280 eşzamanlı UDP/TCP sorgusu zamanında tamamlandı");
                    Check(errors == 0, "Eşzamanlı sorgularda ve canlı güncellemede sıfır hata / sıfır TXID karışması");
                }
            }
        }

        private static void TestMalformedAndOversizedDnsMessages()
        {
            Console.WriteLine("\n--- 5. Bozuk ve Aşırı Büyük DNS Mesajları ---");

            var rules = new DomainRules(new[] { "annoy.test" });
            using (var sink = new DnsSink(rules, IPAddress.Loopback, 0))
            {
                Check(sink.Reply(null, 0) == 0, "Null tampon reddedildi");
                Check(sink.Reply(new byte[16], 16) == 0, "16 bayt kısa başlık reddedildi");
                Check(sink.Reply(new byte[5000], 5000) == 0, "4096 bayt üstü aşırı büyük sorgu reddedildi");

                byte[] loopPkt = BuildQuery(1, "annoy.test", 1);
                loopPkt[12] = 0xC0; loopPkt[13] = 0x0C;
                Check(sink.Reply(loopPkt, loopPkt.Length) == 0, "Sıkıştırma işaretçisi döngüsü reddedildi");

                var overLabel = new List<byte> { 0, 1, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 64 };
                for (int i = 0; i < 64; i++) overLabel.Add((byte)'a');
                overLabel.AddRange(new byte[] { 4, (byte)'t', (byte)'e', (byte)'s', (byte)'t', 0, 0, 1, 0, 1 });
                Check(sink.Reply(overLabel.ToArray(), overLabel.Count) == 0, "64 baytlık aşırı uzun etiket reddedildi");

                var overTotal = new List<byte> { 0, 2, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
                for (int l = 0; l < 5; l++)
                {
                    overTotal.Add(55);
                    for (int c = 0; c < 55; c++) overTotal.Add((byte)'x');
                }
                overTotal.AddRange(new byte[] { 0, 0, 1, 0, 1 });
                Check(sink.Reply(overTotal.ToArray(), overTotal.Count) == 0, "253 karakteri aşan toplam alan adı reddedildi");

                byte[] ctrlPkt = BuildQuery(3, "annoy.test", 1);
                ctrlPkt[14] = (byte)' ';
                Check(sink.Reply(ctrlPkt, ctrlPkt.Length) == 0, "Etiket içi boşluk/kontrol karakteri reddedildi");

                byte[] badOp = BuildQuery(4, "annoy.test", 1);
                badOp[2] = 0x11;
                Check(sink.Reply(badOp, badOp.Length) == 0, "Standart dışı OPCODE reddedildi");

                byte[] withAns = BuildQuery(5, "annoy.test", 1);
                withAns[7] = 1;
                Check(sink.Reply(withAns, withAns.Length) == 0, "Cevap kaydı taşıyan sahte sorgu reddedildi");

                var ep = new IPEndPoint(IPAddress.Loopback, sink.Port);
                using (var slowClient = new TcpClient())
                {
                    slowClient.Connect(ep);
                    NetworkStream slowStream = slowClient.GetStream();
                    slowStream.WriteByte(0x00);

                    byte[] fastReply = SendDns(ep, true, BuildQuery(0x4242, "annoy.test", 1));
                    Check((fastReply[3] & 0x0F) == 3, "Yavaş/yarım TCP bağlantısı diğer eşzamanlı TCP istemcilerini engellemiyor");
                }

                using (var overTcp = new TcpClient())
                {
                    overTcp.Connect(ep);
                    NetworkStream ns = overTcp.GetStream();
                    ns.WriteByte(0x13); ns.WriteByte(0x88);
                    ns.Flush();
                    int b = ns.ReadByte();
                    Check(b == -1, "TCP üzerinde 4096 bayt üstü çerçeve anında kapatıldı");
                }
            }
        }

        private static void TestBlocklistUpdateAndFailures()
        {
            Console.WriteLine("\n--- 6. Atomik Liste Güncelleme, Başarısızlık ve İzin Koruma ---");

            string dir = Path.Combine(Path.GetTempPath(), "etodpx-p2-list-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                File.WriteAllText(Path.Combine(dir, "adblock.txt"),
                    "# Başlangıç listesi\r\nold-ad.test\r\n!inline-allow.new-ad-0.test\r\n", Encoding.UTF8);
                File.WriteAllText(Path.Combine(dir, "allowlist.txt"),
                    "user-allow.new-ad-1.test\r\n", Encoding.UTF8);
                File.WriteAllText(Path.Combine(dir, "adblock.conf"),
                    "min_remote_rules = 50\r\n", Encoding.UTF8);

                string mode = "ok";
                var fetcher = new MockFetcher
                {
                    Handler = delegate(string url, Stream dst, long max)
                    {
                        if (mode == "timeout") throw new WebException("Zaman aşımı", WebExceptionStatus.Timeout);
                        if (mode == "html")
                        {
                            byte[] html = Encoding.UTF8.GetBytes("<!DOCTYPE html><html><body>Captive Portal</body></html>");
                            dst.Write(html, 0, html.Length);
                            return html.Length;
                        }
                        if (mode == "truncated")
                        {
                            byte[] tiny = Encoding.UTF8.GetBytes("only-one.test\r\nonly-two.test\r\n");
                            dst.Write(tiny, 0, tiny.Length);
                            return tiny.Length;
                        }
                        if (mode == "binary")
                        {
                            byte[] bin = { 0x89, 0x50, 0x4E, 0x47, 0x00, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x01, 0x02 };
                            dst.Write(bin, 0, bin.Length);
                            return bin.Length;
                        }

                        var sb = new StringBuilder();
                        sb.AppendLine("# Title: Test HaGeZi Light");
                        sb.AppendLine("# Version: 2027.0101");
                        sb.AppendLine("# License: GPL-3.0");
                        for (int i = 0; i < 120; i++)
                            sb.AppendLine("new-ad-" + i + ".test");
                        byte[] payload = Encoding.UTF8.GetBytes(sb.ToString());
                        dst.Write(payload, 0, payload.Length);
                        return payload.Length;
                    }
                };

                var mgr = new BlocklistManager(dir, fetcher);
                var policy = new MockReliabilityPolicy();
                using (var ads = new AdBlocker(policy, 0))
                {
                    string notice;
                    ads.Start(mgr.LoadRules(out notice));
                    var ep = new IPEndPoint(IPAddress.Loopback, ads.Port);

                    BlocklistUpdateResult okRes = mgr.Update("https://example.test/list.txt");
                    ads.ReloadRules(okRes.Rules);

                    Check(File.Exists(mgr.LastGoodPath), "Son çalışan liste (adblock.lastgood.txt) yedeklendi");
                    BlocklistMetadata meta = mgr.LoadMetadata();
                    Check(meta != null && meta.SourceTitle == "Test HaGeZi Light" &&
                          meta.SourceVersion == "2027.0101" && meta.SourceLicense == "GPL-3.0" &&
                          meta.BlockCount == 120 && meta.Sha256.Length == 64 &&
                          meta.UpdatedUtc > DateTime.UtcNow.AddMinutes(-5),
                          "Liste kaynağı, sürüm, lisans, SHA-256 ve güncelleme tarihi kaydedildi");

                    Check(!okRes.Rules.Blocks("user-allow.new-ad-1.test") &&
                          !okRes.Rules.Blocks("inline-allow.new-ad-0.test") &&
                          okRes.Rules.Blocks("new-ad-2.test"),
                          "Hem allowlist.txt hem satır içi !izin kuralları güncellemede korundu");

                    foreach (string failMode in new[] { "timeout", "html", "truncated", "binary" })
                    {
                        mode = failMode;
                        bool threw = false;
                        try { mgr.Update("https://example.test/list.txt"); }
                        catch { threw = true; }
                        Check(threw, "Bozuk/eksik güncelleme reddedildi (" + failMode + ")");

                        byte[] liveCheck = SendDns(ep, false, BuildQuery(0x3333, "new-ad-5.test", 1));
                        Check(ads.IsRunning && (liveCheck[3] & 0x0F) == 3,
                            "Başarısız güncellemede (" + failMode + ") çalışan AdBlocker kesintisiz devam etti");
                    }

                    File.WriteAllText(mgr.BlocklistPath, "<!DOCTYPE html>bozuk dosya", Encoding.UTF8);
                    string recNotice;
                    DomainRules recovered = mgr.LoadRules(out recNotice);
                    Check(recovered.BlockCount > 0 && !string.IsNullOrEmpty(recNotice),
                        "Bozulan ana listede son çalışan yedek otomatik geri yüklendi");
                }
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        private static void TestFourToggleCombinationsAndScope()
        {
            Console.WriteLine("\n--- 7. Dört Bağımsız Açma/Kapama Kombinasyonu ve Kapsam Disiplini ---");

            var info = new ProcessStartInfo(
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "etodpx-terminal.exe"), "--izole")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8
            };

            // 'g' tusu yok sayilmali (yeniden cizim veya gizli liste guncelleme tetiklememeli).
            using (Process p = Process.Start(info))
            {
                p.StandardInput.WriteLine("12g12q");
                p.StandardInput.Close();
                if (!p.WaitForExit(8000))
                {
                    try { p.Kill(); } catch { }
                    throw new TimeoutException("İzole terminal kapanmadı.");
                }

                string text = p.StandardOutput.ReadToEnd().Replace("\r\n", "\n");
                Check(!text.Contains("RAM") && !text.Contains("CPU") && !text.Contains("FPS") &&
                      !text.Contains("ping") && !text.Contains("Liste güncellendi") &&
                      !text.Contains("Güncelleme başarısız") && text.IndexOf('\x1b') < 0,
                      "Terminal arayüzünde gereksiz sayaç, dashboard, gizli G tuşu ve yönlendirilmiş çıktıda ANSI kaçışı yok");
                Check(text.Contains("\u2502  ETODPX\n") &&
                      text.Contains("\u2502  1 Aç/Kapat    2 Aç/Kapat    B Arka Plan    Q Çıkış\n"),
                      "Minimal monokrom terminal başlığı (│  ETODPX) ve alt kısayol satırı doğrulandı");

                int idx = 0;
                string[][] pairs =
                {
                    new[] { "KAPALI", "KAPALI" },
                    new[] { "AÇIK", "KAPALI" },
                    new[] { "AÇIK", "AÇIK" },
                    new[] { "KAPALI", "AÇIK" },
                    new[] { "KAPALI", "KAPALI" }
                };
                for (int i = 0; i < pairs.Length; i++)
                {
                    string dState = pairs[i][0];
                    string aState = pairs[i][1];
                    string dSlider = dState == "AÇIK" ? "\u2591\u2591\u2591\u2591\u2591\u2591\u2588\u2588" : "\u2588\u2588\u2591\u2591\u2591\u2591\u2591\u2591";
                    string aSlider = aState == "AÇIK" ? "\u2591\u2591\u2591\u2591\u2591\u2591\u2588\u2588" : "\u2588\u2588\u2591\u2591\u2591\u2591\u2591\u2591";
                    string expected =
                        "       \u2502   1   " + "DPI".PadRight(28) + dState.PadLeft(6) + "   " + dSlider + "\n" +
                        "       \u2502\n" +
                        "       \u2502   2   " + "DNS AdBlocker".PadRight(28) + aState.PadLeft(6) + "   " + aSlider;

                    idx = text.IndexOf(expected, idx, StringComparison.Ordinal);
                    Check(idx >= 0, "Bağımsız durum kombinasyonu doğrulandı: DPI=" + dState + " | DNS AdBlocker=" + aState);
                    idx += expected.Length;
                }
                Check(p.ExitCode == 0, "Dört durum geçişi sonrası temiz çıkış");
            }
        }

        private static void TestCrashRollbackAndEnvironmentSimulations()
        {
            Console.WriteLine("\n--- 8. İşlem Kaydı, Ağ Değişimi ve Kurtarma Simülasyonları ---");

            string dir = Path.Combine(Path.GetTempPath(), "etodpx-p2-rel-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var rules = new DomainRules(new[] { "ads.crash.test" });
                var policy = new MockReliabilityPolicy();
                var upstream = new LoopbackMockUpstream { Failovers = new[] { "9.9.9.9" } };
                var journal = new DnsJournal(dir);

                policy.FailApply = true;
                using (var adsFail = new AdBlocker(policy, 0, upstream, dir, false))
                {
                    Throws<IOException>(() => adsFail.Start(rules), "Açılış sırasında ilke hatası yakalandı");
                    Check(!adsFail.IsRunning && !policy.Applied && journal.Read() == null,
                        "Yarım kalan açılış işlem kaydını ve ilkeyi temizledi");
                }
                policy.FailApply = false;

                using (var ads = new AdBlocker(policy, 0, upstream, dir, false))
                {
                    ads.Start(rules);
                    DnsJournalEntry activeEntry = journal.Read();
                    // Faz 2.1: NRPT icine yalnizca 127.0.0.1 yazilir (fail-open ikincil DNS yok).
                    Check(activeEntry != null && activeEntry.State == DnsJournalState.Active &&
                          activeEntry.AssignedServers == "127.0.0.1" &&
                          activeEntry.OriginalAdapterDns == "9.9.9.9",
                          "Açılışta güvenli işlem kaydı (yalnızca 127.0.0.1 NRPT + adaptör özeti) yazıldı");

                    upstream.Failovers = new[] { "1.1.1.1" };
                    ads.HandleEnvironmentChange();
                    Check(ads.IsRunning && upstream.RefreshCalls >= 2,
                        "Uyku dönüşü ve ağ adaptörü değişiminde üst çözümleyici yenilendi");
                }
                Check(journal.Read() == null && !policy.Applied,
                    "Normal kapanışta DNS geri alındı ve işlem kaydı temizlendi");

                journal.MarkActive(journal.BeginApply(new[] { "127.0.0.1" }, new[] { "1.1.1.1" }),
                    new[] { "127.0.0.1" });
                policy.Applied = true;

                string recMsg;
                bool recovered = AdBlocker.RecoverIfNeeded(policy, dir, false, out recMsg);
                Check(recovered && !policy.Applied && journal.Read() == null && !string.IsNullOrEmpty(recMsg),
                    "Çökme sonrası açılışta DNS otomatik kurtarıldı");

                journal.BeginApply(new[] { "127.0.0.1" }, new[] { "8.8.8.8" });
                policy.Applied = true;
                policy.FailRestore = true;
                Throws<InvalidOperationException>(
                    () => AdBlocker.RecoverIfNeeded(policy, dir, false, out recMsg),
                    "Kurtarma mekanizması kendi içinde hata verirse açık hata bildiriyor");
                DnsJournalEntry faulted = journal.Read();
                Check(faulted != null && faulted.State == DnsJournalState.Faulted && faulted.LastError.Length > 0,
                    "Başarısız kurtarma işlem kaydında Faulted olarak korundu");

                policy.FailRestore = false;
                Check(AdBlocker.RecoverIfNeeded(policy, dir, false, out recMsg) && journal.Read() == null,
                    "Kurtarma hatası giderildiğinde ikinci deneme başarıyla temizledi");

                string lastFault = null;
                using (var ads = new AdBlocker(policy, 0, upstream, dir, false))
                {
                    ads.Fault += delegate(string m) { lastFault = m; };
                    ads.Start(rules);
                    int restoresBefore = policy.RestoreCalls;
                    policy.Health = DnsPolicyHealth.Tampered;
                    ads.HandleEnvironmentChange();
                    Check(!ads.IsRunning && policy.RestoreCalls == restoresBefore &&
                          policy.Applied && !string.IsNullOrEmpty(lastFault),
                          "Başka yazılım kuralı değiştirdiğinde yabancı ayar silinmeden AdBlocker durdu");
                }

                policy.Applied = false;
                policy.Health = DnsPolicyHealth.Healthy;
                lastFault = null;
                using (var ads = new AdBlocker(policy, 0, upstream, dir, false))
                {
                    ads.Fault += delegate(string m) { lastFault = m; };
                    ads.Start(rules);
                    policy.Health = DnsPolicyHealth.Overridden;
                    ads.HandleEnvironmentChange();
                    Check(!ads.IsRunning && !policy.Applied && !string.IsNullOrEmpty(lastFault),
                        "Başka yazılım kök DNS'i devraldığında EtoDPX yalnızca kendi kuralını geri aldı");
                }
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        // =========================================================================
        // FAZ 2.1 SERTLESTIRME TESTLERI
        // =========================================================================

        private static void TestNativeNrptIsolatedRegistry()
        {
            Console.WriteLine("\n--- 9. Süreç İçi Win32 Volatile NativeNrpt (İzole Kayıt Anahtarı) ---");

            string hkcuSub = @"Software\EtoDPX_Test_Nrpt_" + Guid.NewGuid().ToString("N");
            int flushCalls = 0;
            try
            {
                NativeNrptPolicy nrpt = NativeNrptPolicy.CreateForTesting(hkcuSub, true, delegate { flushCalls++; });
                var rules = new DomainRules(new[] { "ads.nrpt.test" });

                // Yabanci split-DNS kurali (.vpn.internal) onceden var olsun: birlikte yasamali ve silinmemeli!
                using (RegistryKey splitKey = Registry.CurrentUser.CreateSubKey(hkcuSub + @"\DnsPolicyConfig\{FOREIGN-SPLIT}"))
                {
                    splitKey.SetValue("Version", 1, RegistryValueKind.DWord);
                    splitKey.SetValue("Name", new[] { ".vpn.internal" }, RegistryValueKind.MultiString);
                    splitKey.SetValue("GenericDNSServers", "10.200.0.1", RegistryValueKind.String);
                    splitKey.SetValue("ConfigOptions", 8, RegistryValueKind.DWord);
                }

                // Failover listesi gecilse bile NRPT'ye YALNIZCA "127.0.0.1" yazilmali ve ConfigOptions EN SON yazilmali.
                nrpt.ApplyCatchAll(new[] { "8.8.8.8", "1.1.1.1" }, rules);

                string[] order = nrpt.GetLastWriteSequence();
                Check(order.Length == 6 &&
                      order[0] == "Version" &&
                      order[1] == "Name" &&
                      order[2] == "GenericDNSServers" &&
                      order[3] == "DisplayName" &&
                      order[4] == "Comment" &&
                      order[5] == "ConfigOptions",
                      "NRPT değer yazım sırası doğru (ConfigOptions=0x8 en son yazıldı)");

                using (RegistryKey ownedKey = Registry.CurrentUser.OpenSubKey(
                    hkcuSub + @"\DnsPolicyConfig\" + NativeNrptPolicy.OwnedSubKeyName, false))
                {
                    Check(ownedKey != null &&
                          nrpt.LastRuleDisposition == NativeNrptPolicy.REG_CREATED_NEW_KEY &&
                          nrpt.ProbeRuleKeyIsKernelVolatile(),
                          "Win32 REG_OPTION_VOLATILE kural anahtarı oluşturuldu (REG_CREATED_NEW_KEY + çekirdek 1021 kanıtı)");
                    string servers = ownedKey.GetValue("GenericDNSServers") as string;
                    Check(servers == "127.0.0.1", "NRPT GenericDNSServers yalnızca 127.0.0.1 içeriyor (fail-open ikincil DNS yok)");
                }

                Check(nrpt.CheckHealth() == DnsPolicyHealth.Healthy && flushCalls == 1,
                    "NativeNrpt sağlık yoklaması HEALTHY ve DnsFlushResolverCache çağrıldı");

                nrpt.Restore();
                Check(nrpt.CheckHealth() == DnsPolicyHealth.Missing && flushCalls == 2,
                    "NativeNrpt geri alma sonrası kural temizlendi");

                using (RegistryKey splitVerify = Registry.CurrentUser.OpenSubKey(hkcuSub + @"\DnsPolicyConfig\{FOREIGN-SPLIT}", false))
                {
                    Check(splitVerify != null, "Yabancı split-DNS (.vpn.internal) anahtarı hiç dokunulmadan korundu");
                }

                // Onceden kalici (non-volatile) anahtar varken Apply cagrildiginda silinip gercek REG_OPTION_VOLATILE olarak yeniden olusturulmali.
                NativeNrptPolicy legacyNonVolatile = NativeNrptPolicy.CreateForTesting(hkcuSub, false, null);
                legacyNonVolatile.Apply(rules);
                Check(!legacyNonVolatile.ProbeRuleKeyIsKernelVolatile(),
                    "Önceden var olan eski kural kalıcı (non-volatile) olarak hazırlandı");

                nrpt.Apply(rules);
                Check(nrpt.LastRuleDisposition == NativeNrptPolicy.REG_CREATED_NEW_KEY &&
                      nrpt.ProbeRuleKeyIsKernelVolatile(),
                      "Kalıcı anahtar silinip REG_CREATED_NEW_KEY (1) ile gerçek REG_OPTION_VOLATILE olarak yeniden oluşturuldu");
                nrpt.Restore();
                Check(nrpt.CheckHealth() == DnsPolicyHealth.Missing,
                    "Önceki sürümden kalma kalıcı (non-volatile) EtoDPX kuralı da temizlendi");

                // Eski Faz 0 Sort-Object siralamali tireli alan adlariyla yazilmis EtoDPX kurali kilitlemeden temizlenmeli.
                using (RegistryKey legacyFaz0 = Registry.CurrentUser.CreateSubKey(
                    hkcuSub + @"\DnsPolicyConfig\{LEGACY-FAZ0-GUID}"))
                {
                    legacyFaz0.SetValue("Version", 1, RegistryValueKind.DWord);
                    legacyFaz0.SetValue("Name", new[] { "a-b.ads.test", "a_b.ads.test" }, RegistryValueKind.MultiString);
                    legacyFaz0.SetValue("GenericDNSServers", "127.0.0.1", RegistryValueKind.String);
                    legacyFaz0.SetValue("DisplayName", NativeNrptPolicy.RuleTitleV1, RegistryValueKind.String);
                    legacyFaz0.SetValue("Comment", NativeNrptPolicy.OwnerPrefix + "powershell-sort-object-hash", RegistryValueKind.String);
                    legacyFaz0.SetValue("ConfigOptions", 8, RegistryValueKind.DWord);
                }
                nrpt.Restore();
                using (RegistryKey legacyCheck = Registry.CurrentUser.OpenSubKey(
                    hkcuSub + @"\DnsPolicyConfig\{LEGACY-FAZ0-GUID}", false))
                using (RegistryKey splitStill = Registry.CurrentUser.OpenSubKey(
                    hkcuSub + @"\DnsPolicyConfig\{FOREIGN-SPLIT}", false))
                {
                    Check(legacyCheck == null && splitStill != null,
                        "Faz 0 Sort-Object farklı sıralamalı eski EtoDPX kuralı hata fırlatmadan silindi, yabancı kural korundu");
                }

                // Calisma sirasinda kurcalanmis (Tampered) aktif kural CheckHealth tarafindan yakalanmali, Restore kilitlenmemeli.
                nrpt.Apply(rules);
                using (RegistryKey tamperKey = Registry.CurrentUser.OpenSubKey(
                    hkcuSub + @"\DnsPolicyConfig\" + NativeNrptPolicy.OwnedSubKeyName, true))
                {
                    tamperKey.SetValue("GenericDNSServers", "198.51.100.99", RegistryValueKind.String);
                }
                Check(nrpt.CheckHealth() == DnsPolicyHealth.Tampered, "Dışarıdan değiştirilen aktif kural TAMPERED olarak tespit edildi");
                nrpt.Restore();
                Check(nrpt.CheckHealth() == DnsPolicyHealth.Missing, "EtoDPX sahiplik damgalı bozulmuş kural kilitlenmeden temizlendi");

                // GPO cakismasi (salt okunur kontrol): GPO altinda kural varsa Apply reddetmeli ve GPO'ya dokunmamali.
                using (RegistryKey gpoRule = Registry.CurrentUser.CreateSubKey(hkcuSub + @"\GpoDnsPolicyConfig\{CORP-GPO}"))
                {
                    gpoRule.SetValue("ConfigOptions", 8, RegistryValueKind.DWord);
                }
                Throws<InvalidOperationException>(() => nrpt.Apply(rules), "Etkin GPO kuralı varken yerel NRPT reddedildi");
                using (RegistryKey gpoCheck = Registry.CurrentUser.OpenSubKey(hkcuSub + @"\GpoDnsPolicyConfig\{CORP-GPO}", false))
                {
                    Check(gpoCheck != null, "GPO kayıt anahtarına kesinlikle dokunulmadı");
                }
            }
            finally
            {
                try { Registry.CurrentUser.DeleteSubKeyTree(hkcuSub, false); } catch { }
            }
        }

        private static void TestCrashGuardianRealProcessKill()
        {
            Console.WriteLine("\n--- 10. --koruyucu <PID> Çökme Bekçisi Gerçek Process.Kill() Testi ---");

            string hkcuSub = @"Software\EtoDPX_Test_Guard_" + Guid.NewGuid().ToString("N");
            string journalDir = Path.Combine(Path.GetTempPath(), "etodpx-guard-j-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(journalDir);
            string exePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "etodpx-terminal.exe");

            Process victim = null;
            Process guardian = null;
            try
            {
                // 1) Kurban ana sureci baslat (--izole kipinde stdin bekler).
                var victimPsi = new ProcessStartInfo(exePath, "--izole")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true
                };
                victim = Process.Start(victimPsi);

                // 2) Izole HKCU altina aktif EtoDPX kurali, yabanci kural ve DnsJournal yaz.
                NativeNrptPolicy testBackend = NativeNrptPolicy.CreateForTesting(hkcuSub, true, null);
                testBackend.Apply(new DomainRules(new[] { "ads.guardian.test" }));
                using (RegistryKey foreign = Registry.CurrentUser.CreateSubKey(hkcuSub + @"\DnsPolicyConfig\{KEEP-ME}"))
                {
                    foreign.SetValue("Name", new[] { ".corp.internal" }, RegistryValueKind.MultiString);
                }

                var journal = new DnsJournal(journalDir);
                journal.MarkActive(journal.BeginApply(new[] { "127.0.0.1" }, new[] { "1.1.1.1" }), new[] { "127.0.0.1" });

                // 3) Bekci surecini (--koruyucu <victimPid>) baslat ve hazir sinyalini bekle.
                using (var readyEvt = new EventWaitHandle(
                    false, EventResetMode.ManualReset, NrptCrashGuardian.BuildReadyEventName(victim.Id)))
                {
                    string guardArgs = "--koruyucu " + victim.Id.ToString(CultureInfo.InvariantCulture) +
                                       " --test-hkcu \"" + hkcuSub + "\" --test-gunluk \"" + journalDir + "\"";
                    var guardPsi = new ProcessStartInfo(exePath, guardArgs)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    guardian = Process.Start(guardPsi);
                    Check(readyEvt.WaitOne(4000), "Çökme bekçisi ana sürece bağlandı (%0 CPU kernel beklemesi)");
                }

                // 4) Kurban sureci TerminateProcess (Process.Kill) ile ANINDA oldur ve temizlik suresini olc!
                var sw = Stopwatch.StartNew();
                victim.Kill();
                victim.WaitForExit(2000);
                bool guardExited = guardian.WaitForExit(2000);
                sw.Stop();

                Check(guardExited && guardian.ExitCode == 0, "Çökme bekçisi temiz çıkış koduyla (0) tamamlandı");
                Check(sw.ElapsedMilliseconds < 500,
                    "Process.Kill() sonrası bekçi NRPT temizliğini 500 ms altında tamamladı (" + sw.ElapsedMilliseconds + " ms)");
                Check(testBackend.CheckHealth() == DnsPolicyHealth.Missing,
                    "Zorla öldürülen sürecin EtoDPX NRPT kuralı bekçi tarafından otomatik silindi");

                using (RegistryKey foreignAfter = Registry.CurrentUser.OpenSubKey(hkcuSub + @"\DnsPolicyConfig\{KEEP-ME}", false))
                {
                    Check(foreignAfter != null, "Bekçi temizliği yabancı NRPT kuralına dokunmadı");
                }

                DnsJournalEntry afterEntry = journal.Read();
                Check(afterEntry != null && afterEntry.State == DnsJournalState.RecoveredByGuardian,
                    "Bekçi DnsJournal durumunu RecoveredByGuardian olarak güncelledi");
            }
            finally
            {
                if (victim != null) { try { if (!victim.HasExited) victim.Kill(); } catch { } victim.Dispose(); }
                if (guardian != null) { try { if (!guardian.HasExited) guardian.Kill(); } catch { } guardian.Dispose(); }
                try { Registry.CurrentUser.DeleteSubKeyTree(hkcuSub, false); } catch { }
                try { Directory.Delete(journalDir, true); } catch { }
            }
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr CommandLineToArgvW(string lpCmdLine, out int pNumArgs);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern IntPtr LocalFree(IntPtr hMem);

        private static string[] ParseCommandLine(string commandLine)
        {
            int count;
            IntPtr argv = CommandLineToArgvW(commandLine, out count);
            if (argv == IntPtr.Zero) throw new Exception("CommandLineToArgvW başarısız.");
            try
            {
                var parsed = new string[count];
                for (int i = 0; i < count; i++)
                    parsed[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size));
                return parsed;
            }
            finally { LocalFree(argv); }
        }

        private static int FindGuardianPid(int parentPid)
        {
            string query = "SELECT ProcessId, CommandLine FROM Win32_Process WHERE ParentProcessId = " +
                           parentPid.ToString(CultureInfo.InvariantCulture);
            using (var searcher = new ManagementObjectSearcher(query))
            using (ManagementObjectCollection found = searcher.Get())
            {
                foreach (ManagementBaseObject p in found)
                {
                    string line = p["CommandLine"] as string;
                    if (line != null && line.Contains("--koruyucu " + parentPid.ToString(CultureInfo.InvariantCulture) + " "))
                        return Convert.ToInt32(p["ProcessId"], CultureInfo.InvariantCulture);
                }
            }
            return 0;
        }

        // Kapi 3 regresyonu: onceki testler gunluk dizinini sonunda '\' olmadan verdigi icin uretimdeki
        // AppDomain.BaseDirectory bicimini ("...\bin\") hic denememisti. Burada menuyu, AdBlocker'i ve
        // bekciyi test sureci degil, gercek etodpx-terminal.exe calistirir.
        private static void TestRealTerminalCliGuardianEndToEnd()
        {
            Console.WriteLine("\n--- 10b. Gerçek etodpx-terminal.exe Uçtan Uca Bekçi Testi (WorkingDirectory=System32) ---");

            string[] samples = { @"C:\a\bin\", @"C:\bir bosluk\bin\", @"C:\a\bin", @"C:\a\\", "a\"b", "a\\\"b", "" };
            bool roundTrip = true;
            foreach (string s in samples)
            {
                string[] parsed = ParseCommandLine("x.exe " + GuardianProcessSession.QuoteArgument(s) + " son");
                roundTrip &= parsed.Length == 3 && parsed[1] == s && parsed[2] == "son";
            }
            Check(roundTrip, "QuoteArgument çıktısı CommandLineToArgvW ile birebir geri okundu (sondaki \\ dahil)");

            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string exePath = Path.Combine(baseDir, "etodpx-terminal.exe");
            string hkcuSub = @"Software\EtoDPX_Test_Cli_" + Guid.NewGuid().ToString("N");
            string journalDir = Path.Combine(Path.GetTempPath(), "etodpx cli j " + Guid.NewGuid().ToString("N")) + @"\";
            Directory.CreateDirectory(journalDir);
            NativeNrptPolicy view = NativeNrptPolicy.CreateForTesting(hkcuSub, true, null);

            Process terminal = null;
            Process guardian = null;
            try
            {
                Check(baseDir.EndsWith(@"\", StringComparison.Ordinal),
                    "Üretim günlük dizini (BaseDirectory) '\\' ile bitiyor; test aynı biçimi kullanıyor");

                using (RegistryKey foreign = Registry.CurrentUser.CreateSubKey(hkcuSub + @"\DnsPolicyConfig\{KEEP-ME}"))
                {
                    foreign.SetValue("Name", new[] { ".corp.internal" }, RegistryValueKind.MultiString);
                }

                var psi = new ProcessStartInfo(exePath,
                    "--test-hkcu " + GuardianProcessSession.QuoteArgument(hkcuSub) +
                    " --test-gunluk " + GuardianProcessSession.QuoteArgument(journalDir))
                {
                    WorkingDirectory = Environment.SystemDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };

                var transcript = new StringBuilder();
                using (var adOn = new ManualResetEvent(false))
                {
                    terminal = new Process { StartInfo = psi };
                    terminal.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
                    {
                        if (e.Data == null) return;
                        lock (transcript) transcript.AppendLine(e.Data);
                        if ((e.Data.IndexOf("DNS AdBlocker", StringComparison.Ordinal) >= 0 &&
                             e.Data.IndexOf("AÇIK", StringComparison.Ordinal) >= 0) ||
                            e.Data.StartsWith("AdBlocker : AÇIK", StringComparison.Ordinal))
                        {
                            try { adOn.Set(); } catch (ObjectDisposedException) { }
                        }
                    };
                    terminal.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                    {
                        if (e.Data != null) lock (transcript) transcript.AppendLine("[ERR] " + e.Data);
                    };
                    terminal.Start();
                    terminal.BeginOutputReadLine();
                    terminal.BeginErrorReadLine();
                    terminal.StandardInput.WriteLine("2");
                    terminal.StandardInput.Flush();

                    bool opened = adOn.WaitOne(15000);
                    string log;
                    lock (transcript) log = transcript.ToString();
                    Check(opened && view.CheckHealth() == DnsPolicyHealth.Healthy,
                        "Gerçek CLI '2' tuşuyla AdBlocker'ı açtı, bekçi el sıkışması tamamlandı ve NRPT kuralı yazıldı" +
                        (opened ? "" : "\n" + log));
                }

                int guardianPid = FindGuardianPid(terminal.Id);
                Check(guardianPid > 0, "Terminalin gerçek --koruyucu alt süreci çalışıyor (PID=" + guardianPid + ")");
                guardian = Process.GetProcessById(guardianPid);
                IntPtr keepHandle = guardian.Handle; // ExitCode surec bittikten sonra da okunabilsin
                Check(keepHandle != IntPtr.Zero && !guardian.HasExited, "Bekçi Process.Kill() öncesinde canlı");

                var sw = Stopwatch.StartNew();
                terminal.Kill();
                bool guardExited = guardian.WaitForExit(10000);
                sw.Stop();

                Check(guardExited && guardian.ExitCode == 0,
                    "Bekçi çökmeden 0 koduyla çıktı (kod=" + (guardExited ? "0x" + guardian.ExitCode.ToString("X8") : "çalışıyor") +
                    ", " + sw.ElapsedMilliseconds + " ms)");
                Check(view.CheckHealth() == DnsPolicyHealth.Missing, "Process.Kill() sonrası EtoDPX NRPT kuralı silindi");

                using (RegistryKey foreignAfter = Registry.CurrentUser.OpenSubKey(hkcuSub + @"\DnsPolicyConfig\{KEEP-ME}", false))
                {
                    Check(foreignAfter != null, "Yabancı NRPT kuralı korundu");
                }

                DnsJournalEntry after = new DnsJournal(journalDir).Read();
                Check(after != null && after.State == DnsJournalState.RecoveredByGuardian,
                    "Günlük RecoveredByGuardian durumunda");

                // Gecersiz gunluk yolu: bekci Ready vermeden cikmali ki ana surec NRPT'yi hic yazmasin.
                Throws<InvalidOperationException>(
                    () => GuardianProcessSession.StartAndWaitReady(
                        exePath, Process.GetCurrentProcess().Id, hkcuSub, "C:\\gecersiz\"yol", 5000).Dispose(),
                    "Geçersiz günlük yolunda bekçi el sıkışması reddedildi (NRPT yazılmaz)");
            }
            finally
            {
                if (terminal != null) { try { if (!terminal.HasExited) terminal.Kill(); } catch { } terminal.Dispose(); }
                if (guardian != null) { try { if (!guardian.HasExited) guardian.Kill(); } catch { } guardian.Dispose(); }
                try { Registry.CurrentUser.DeleteSubKeyTree(hkcuSub, false); } catch { }
                try { Directory.Delete(journalDir, true); } catch { }
            }
        }

        private static void TestWindows11DohSchemaKeepAliveAndChunked()
        {
            Console.WriteLine("\n--- 11. Windows 11 DohInterfaceSettings, Keep-Alive Havuzu ve Chunked DoH ---");

            string hkcuDoh = @"Software\EtoDPX_Test_Doh_" + Guid.NewGuid().ToString("N");
            string testGuid = "{11111111-2222-3333-4444-555555555555}";
            try
            {
                // 1) Gercek Windows 11 DohInterfaceSettings + DohWellKnownServers kayit agacini kur.
                using (RegistryKey wk = Registry.CurrentUser.CreateSubKey(
                    hkcuDoh + @"\Parameters\DohWellKnownServers\1.1.1.1"))
                {
                    wk.SetValue("Template", "https://cloudflare-dns.com/dns-query", RegistryValueKind.String);
                }
                using (RegistryKey wkGoogle = Registry.CurrentUser.CreateSubKey(
                    hkcuDoh + @"\Parameters\DohWellKnownServers\8.8.8.8"))
                {
                    wkGoogle.SetValue("Template", "https://dns.google/dns-query", RegistryValueKind.String);
                }
                using (RegistryKey ifDoh4 = Registry.CurrentUser.CreateSubKey(
                    hkcuDoh + @"\InterfaceSpecificParameters\" + testGuid + @"\DohInterfaceSettings\Doh\1.1.1.1"))
                {
                    ifDoh4.SetValue("DohFlags", 1L, RegistryValueKind.QWord);
                }
                // DohWellKnownServers'ta olmasa bile bilinen saglayici (AdGuard IPv4 & Cloudflare IPv6) eslesmeli!
                using (RegistryKey ifAdg = Registry.CurrentUser.CreateSubKey(
                    hkcuDoh + @"\InterfaceSpecificParameters\" + testGuid + @"\DohInterfaceSettings\Doh\94.140.14.14"))
                {
                    ifAdg.SetValue("DohFlags", 1L, RegistryValueKind.QWord);
                }
                using (RegistryKey ifDoh6 = Registry.CurrentUser.CreateSubKey(
                    hkcuDoh + @"\InterfaceSpecificParameters\" + testGuid + @"\DohInterfaceSettings\Doh6\2606:4700:4700::1111"))
                {
                    ifDoh6.SetValue("DohFlags", 1L, RegistryValueKind.QWord);
                }

                DohRegistrySnapshot snap = DohRegistrySnapshot.ReadFromRegistry(Registry.CurrentUser, hkcuDoh, null);

                DohConnectionPool.EndpointTarget tCf4 = SystemDnsUpstream.ResolveDohTarget(IPAddress.Parse("1.1.1.1"), testGuid, snap);
                DohConnectionPool.EndpointTarget tCf6 = SystemDnsUpstream.ResolveDohTarget(IPAddress.Parse("2606:4700:4700::1111"), testGuid, snap);
                DohConnectionPool.EndpointTarget tAdg = SystemDnsUpstream.ResolveDohTarget(IPAddress.Parse("94.140.14.14"), testGuid, snap);
                DohConnectionPool.EndpointTarget tInactiveGoogle = SystemDnsUpstream.ResolveDohTarget(IPAddress.Parse("8.8.8.8"), testGuid, snap);
                DohConnectionPool.EndpointTarget tRouter = SystemDnsUpstream.ResolveDohTarget(IPAddress.Parse("192.168.1.1"), testGuid, snap);

                Check(tCf4 != null && tCf4.Host == "cloudflare-dns.com" && tCf4.Path == "/dns-query",
                    "Win11 DohInterfaceSettings\\Doh (DohFlags QWORD bit 0) ile 1.1.1.1 DoH eşleşti");
                Check(tCf6 != null && tCf6.Host == "cloudflare-dns.com",
                    "Win11 DohInterfaceSettings\\Doh6 ile IPv6 DoH eşleşti");
                Check(tAdg != null && tAdg.Host == "dns.adguard-dns.com",
                    "ResolveDohTarget erken dönüş hatası giderildi: bilinen sağlayıcı şablonu (AdGuard) çözüldü");
                Check(tInactiveGoogle == null && tRouter == null,
                    "Arayüzde DoH kapalı olan (8.8.8.8) ve yerel modem (192.168.1.1) için zorla DoH açılmadı");

                // 2) Gercek yerel TLS 1.2 DoH sunucusuna karsi 10 ardisik sorguda TEK TLS el sikismasi (Keep-Alive)
                // ve Transfer-Encoding: chunked yanit dogrulamasi.
                using (var dohSrv = new LocalTlsDohServer("localhost", 0))
                using (SystemDnsUpstream dohUp = SystemDnsUpstream.CreateCustomDohForTesting(
                    dohSrv.EndPoint, "localhost", "/dns-query", dohSrv.ValidateServerCert))
                using (var sink = new DnsSink(new DomainRules(new[] { "ads.doh.test" }), IPAddress.Loopback, 0, dohUp))
                {
                    var sinkEp = new IPEndPoint(IPAddress.Loopback, sink.Port);

                    for (int i = 0; i < 10; i++)
                    {
                        ushort tx = (ushort)(0x5100 + i);
                        byte[] rep = SendDns(sinkEp, false, BuildQuery(tx, "app-" + i + ".discord.com", 1));
                        if (rep[0] != (byte)(tx >> 8) || rep[1] != (byte)tx || (rep[3] & 0x0F) != 0)
                            throw new Exception("Keep-Alive DoH sorgusu başarısız: #" + i);
                    }
                    Check(dohSrv.HttpRequests == 10 && dohSrv.TlsHandshakes == 1,
                        "10 ardışık DoH sorgusunda TEK TLS 1.2 el sıkışması kullanıldı (Keep-Alive havuzu doğrulandı)");

                    // Transfer-Encoding: chunked yanit testi (ayni sicak TLS baglantisi uzerinden!)
                    dohSrv.UseChunkedEncoding = true;
                    for (int i = 0; i < 5; i++)
                    {
                        ushort tx = (ushort)(0x6200 + i);
                        byte[] rep = SendDns(sinkEp, false, BuildQuery(tx, "chunked-" + i + ".roblox.com", 1));
                        if (rep[0] != (byte)(tx >> 8) || rep[1] != (byte)tx || (rep[3] & 0x0F) != 0 ||
                            rep[rep.Length - 4] != 93 || rep[rep.Length - 1] != 34)
                            throw new Exception("Chunked DoH sorgusu başarısız: #" + i);
                    }
                    Check(dohSrv.HttpRequests == 15 && dohSrv.TlsHandshakes == 1,
                        "Transfer-Encoding: chunked DoH yanıtları eksiksiz çözüldü ve Keep-Alive bağlantısını korudu");

                    // Kapanmis baglantida otomatik 1 kez yeniden baglanma testi
                    dohSrv.UseChunkedEncoding = false;
                    dohSrv.DropActiveConnections();
                    Thread.Sleep(30);
                    byte[] reconnRep = SendDns(sinkEp, false, BuildQuery(0x7300, "reconnect.discord.com", 1));
                    Check((reconnRep[3] & 0x0F) == 0 && dohSrv.TlsHandshakes == 2,
                        "Sunucu bağlantıyı kapattığında havuz otomatik yeniden bağlanıp sorguyu kurtardı");
                }
            }
            finally
            {
                try { Registry.CurrentUser.DeleteSubKeyTree(hkcuDoh, false); } catch { }
            }
        }

        private static void TestRfc5452SpoofedResponseRejection()
        {
            Console.WriteLine("\n--- 12. Kriptografik TXID ve RFC 5452 Zehirli Yanıt Reddi ---");

            var seenIds = new HashSet<ushort>();
            for (int i = 0; i < 32; i++)
                seenIds.Add(DnsWireSecurity.NextCryptoTxId());
            Check(seenIds.Count >= 30, "RNGCryptoServiceProvider kriptografik TXID yüksek entropili üretiliyor");

            // Ayni TXID + QR=1 ile yanit donen fakat QNAME veya QTYPE degistiren sahte/zehirli ust sunucu.
            using (var poisonSock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                poisonSock.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                var poisonEp = (IPEndPoint)poisonSock.LocalEndPoint;
                volatileMode = 0;
                bool stopPoison = false;

                var poisonThread = new Thread(delegate()
                {
                    byte[] buf = new byte[1024];
                    EndPoint any = new IPEndPoint(IPAddress.Any, 0);
                    while (!stopPoison)
                    {
                        try
                        {
                            EndPoint rem = any;
                            int n = poisonSock.ReceiveFrom(buf, 0, buf.Length, SocketFlags.None, ref rem);
                            if (n < 17) continue;

                            if (volatileMode == 1)
                            {
                                // TXID ayni ama QNAME "spoofed.com" olarak degistirilmis!
                                byte[] fakeQ = BuildQuery((ushort)((buf[0] << 8) | buf[1]), "spoofed.com", 1);
                                byte[] fakeResp = AsyncDelayedUdpDnsServer.BuildStandardAResponse(fakeQ, fakeQ.Length);
                                poisonSock.SendTo(fakeResp, 0, fakeResp.Length, SocketFlags.None, rem);
                            }
                            else if (volatileMode == 2)
                            {
                                // TXID ve QNAME ayni ama QTYPE A (1) yerine TXT (16) yapilmis!
                                byte[] mutated = new byte[n];
                                Buffer.BlockCopy(buf, 0, mutated, 0, n);
                                mutated[n - 3] = 16; // QTYPE = TXT
                                byte[] fakeResp = AsyncDelayedUdpDnsServer.BuildStandardAResponse(mutated, mutated.Length);
                                poisonSock.SendTo(fakeResp, 0, fakeResp.Length, SocketFlags.None, rem);
                            }
                        }
                        catch
                        {
                            if (stopPoison) return;
                        }
                    }
                }) { IsBackground = true };
                poisonThread.Start();

                try
                {
                    var upstream = new LoopbackMockUpstream { Target = poisonEp };
                    using (var sink = new DnsSink(new DomainRules(new[] { "ads.rfc.test" }), IPAddress.Loopback, 0, upstream))
                    {
                        var sinkEp = new IPEndPoint(IPAddress.Loopback, sink.Port);

                        volatileMode = 1;
                        byte[] repWrongName = SendDns(sinkEp, false, BuildQuery(0x8811, "legit-target.com", 1));
                        Check((repWrongName[3] & 0x0F) == 2,
                            "RFC 5452: Doğru TXID taşıyan ancak farklı QNAME içeren zehirli yanıt reddedildi (SERVFAIL)");

                        volatileMode = 2;
                        byte[] repWrongType = SendDns(sinkEp, false, BuildQuery(0x8822, "legit-target.com", 1));
                        Check((repWrongType[3] & 0x0F) == 2,
                            "RFC 5452: Doğru TXID ve QNAME taşıyan ancak farklı QTYPE içeren zehirli yanıt reddedildi (SERVFAIL)");
                    }
                }
                finally
                {
                    stopPoison = true;
                    try { poisonSock.Close(); } catch { }
                    poisonThread.Join(1000);
                }
            }
        }

        private static volatile int volatileMode;

        private static void TestDelayed64ConcurrentQueriesAndBudget()
        {
            Console.WriteLine("\n--- 13. 80 ms Gecikmeli 64 Eşzamanlı İzinli Sorgu & 1200 ms Süre Bütçesi ---");

            using (var delayedSrv = new AsyncDelayedUdpDnsServer(IPAddress.Loopback, 80))
            {
                var upstream = new LoopbackMockUpstream { Target = delayedSrv.EndPoint };
                using (var sink = new DnsSink(new DomainRules(new[] { "ads.async.test" }), IPAddress.Loopback, 0, upstream))
                {
                    var sinkEp = new IPEndPoint(IPAddress.Loopback, sink.Port);

                    // 1) 64 eszamanli izinli sorgunun bloklanmadan paralel tamamlanmasi
                    int concurrency = 64;
                    Task<bool>[] tasks = new Task<bool>[concurrency];
                    var sw = Stopwatch.StartNew();

                    for (int i = 0; i < concurrency; i++)
                    {
                        int idx = i;
                        tasks[i] = Task.Run(async delegate
                        {
                            ushort tx = (ushort)(0x9000 + idx);
                            byte[] q = BuildQuery(tx, "user-" + idx + ".discord.com", 1);
                            using (var udp = new UdpClient(AddressFamily.InterNetwork))
                            {
                                udp.Connect(sinkEp);
                                await udp.SendAsync(q, q.Length).ConfigureAwait(false);
                                UdpReceiveResult res = await udp.ReceiveAsync().ConfigureAwait(false);
                                byte[] buf = res.Buffer;
                                return buf != null && buf.Length >= 20 &&
                                       buf[0] == (byte)(tx >> 8) && buf[1] == (byte)tx &&
                                       (buf[3] & 0x0F) == 0;
                            }
                        });
                    }

                    bool allCompleted = Task.WaitAll(tasks, 5000);
                    sw.Stop();

                    bool allValid = allCompleted;
                    for (int i = 0; i < concurrency && allValid; i++)
                        if (!tasks[i].Result) allValid = false;

                    Check(allValid, "80 ms gecikmeli 64 eşzamanlı izinli sorgunun tamamı hatasız çözüldü");
                    Check(sw.ElapsedMilliseconds < 650,
                        "64 eşzamanlı izinli sorgu ThreadPool tıkanmadan paralel tamamlandı (" + sw.ElapsedMilliseconds + " ms)");

                    // 2) Ust sunucu 2500 ms takilirsa 1200 ms sure butcesi devreye girip istemciye SERVFAIL donmeli
                    delayedSrv.DelayMs = 2500;
                    var swBudget = Stopwatch.StartNew();
                    byte[] timeoutReply = SendDns(sinkEp, false, BuildQuery(0x9999, "stalled.discord.com", 1));
                    swBudget.Stop();
                    Check((timeoutReply[3] & 0x0F) == 2 && swBudget.ElapsedMilliseconds < 1850,
                        "1200 ms üst süre bütçesi aşıldığında istemci bekletilmeden SERVFAIL döndü (" + swBudget.ElapsedMilliseconds + " ms)");
                }
            }
        }

        // =========================================================================
        // FAZ 2.2 WIN32 YASAM DONGUSU VE PROTOKOL SERTLESTIRME TESTLERI
        // =========================================================================

        [DllImport("user32.dll", EntryPoint = "SendMessageW", ExactSpelling = true)]
        private static extern IntPtr SendMessageW(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        private sealed class FaultableNrptBackendWrapper : INrptPolicyBackend
        {
            private readonly NativeNrptPolicy _inner;
            public bool FailNextRestore;

            public FaultableNrptBackendWrapper(NativeNrptPolicy inner)
            {
                _inner = inner;
            }

            public bool IsVolatile { get { return _inner.IsVolatile; } }
            public void Apply(DomainRules rules) { _inner.Apply(rules); }
            public void ApplyCatchAll(string[] failoverServers, DomainRules rulesForLegacyFallback)
            {
                _inner.ApplyCatchAll(failoverServers, rulesForLegacyFallback);
            }
            public DnsPolicyHealth CheckHealth() { return _inner.CheckHealth(); }

            public void Restore()
            {
                if (FailNextRestore)
                    throw new InvalidOperationException("Simüle edilen geçici Restore hatası.");
                _inner.Restore();
            }
        }

        private sealed class TcpStallThenCorruptUpstream : IDnsUpstream
        {
            public int CallCount;
            public readonly ManualResetEvent FirstQueryTimedOut = new ManualResetEvent(false);
            public readonly ManualResetEvent FirstQueryFinished = new ManualResetEvent(false);

            public int Forward(byte[] query, int queryLength, bool preferTcp, byte[] responseBuffer)
            {
                return ForwardAsync(query, queryLength, preferTcp, responseBuffer, CancellationToken.None).GetAwaiter().GetResult();
            }

            public async Task<int> ForwardAsync(
                byte[] query, int queryLength, bool preferTcp, byte[] responseBuffer, CancellationToken ct)
            {
                int callNo = Interlocked.Increment(ref CallCount);
                if (callNo == 1)
                {
                    // 1200 ms butcesini bilerek as (iptal sinyalini yok sayan asili bir I/O taklit et),
                    // ardindan eski tamponun icine bozuk baytlar yazarak 2. sorgunun tamponunun izole oldugunu kanitla.
                    await Task.Delay(1450).ConfigureAwait(false);
                    FirstQueryTimedOut.Set();
                    for (int i = 0; i < 64 && i < responseBuffer.Length; i++)
                        responseBuffer[i] = 0xFE;
                    await Task.Delay(150).ConfigureAwait(false);
                    FirstQueryFinished.Set();
                    return 64;
                }

                // 2. sorgu tam 1. sorgu eski tamponu kirletirken calisir!
                await Task.Delay(250).ConfigureAwait(false);
                byte[] valid = AsyncDelayedUdpDnsServer.BuildStandardAResponse(query, queryLength);
                Buffer.BlockCopy(valid, 0, responseBuffer, 0, valid.Length);
                return valid.Length;
            }

            public string[] GetFailoverServers() { return new string[0]; }
            public void Refresh() { }
        }

        private static void TestPhase22LifecycleAndProtocolHardening()
        {
            Console.WriteLine("\n--- 14. Faz 2.2 Üretim Yaşam Döngüsü, Tanıtıcı Yalıtımı ve Protokol Sertleştirmesi ---");

            string hkcuSub = @"Software\EtoDPX_Test_P22_" + Guid.NewGuid().ToString("N");
            string journalDir = Path.Combine(Path.GetTempPath(), "etodpx-p22-j-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(journalDir);
            string exePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "etodpx-terminal.exe");
            var rules = new DomainRules(new[] { "ads.phase22.test" });

            try
            {
                // 1) Dogrudan uretim AdBlocker.Start() -> CreateProcessW bekci el sikismasi -> HANDLE_FLAG_INHERIT == 0 -> hizli Stop/Start dongusu
                NativeNrptPolicy nrpt = NativeNrptPolicy.CreateForTesting(hkcuSub, true, null);
                var upstream = new LoopbackMockUpstream();

                using (var ads = new AdBlocker(nrpt, 0, upstream, journalDir, false, exePath))
                {
                    ads.Start(rules);
                    Check(ads.IsRunning && ads.GuardianProcessId > 0 && ads.IsGuardianAlive,
                        "Üretim AdBlocker.Start() -> CreateProcessW bekçi el sıkışması tamamlandı (PID=" + ads.GuardianProcessId + ")");

                    IntPtr hUdp = ads.Ipv4UdpSocketHandle;
                    IntPtr hTcp = ads.Ipv4TcpSocketHandle;
                    uint udpFlags, tcpFlags;
                    bool gotUdp = Win32HandleIsolation.GetHandleInformation(hUdp, out udpFlags);
                    bool gotTcp = Win32HandleIsolation.GetHandleInformation(hTcp, out tcpFlags);
                    Check(gotUdp && gotTcp &&
                          (udpFlags & Win32HandleIsolation.HANDLE_FLAG_INHERIT) == 0u &&
                          (tcpFlags & Win32HandleIsolation.HANDLE_FLAG_INHERIT) == 0u,
                          "GetHandleInformation ile UDP ve TCP dinleyici soketlerinde HANDLE_FLAG_INHERIT == 0 doğrulandı");

                    // Hizli Stop() / Start() dongusu: eski bekci gecikmeli uyanip yeni NRPT kuralini ASLA silmemeli!
                    for (int cycle = 0; cycle < 5; cycle++)
                    {
                        ads.Stop();
                        ads.Start(rules);
                    }
                    Thread.Sleep(150);
                    Check(ads.IsRunning && ads.IsGuardianAlive && nrpt.CheckHealth() == DnsPolicyHealth.Healthy,
                        "5 ardışık hızlı Stop()/Start() döngüsü sonrası NRPT kuralı HEALTHY ve yeni bekçi aktif");

                    ads.Stop();
                    Check(!ads.IsRunning && !ads.IsGuardianAlive && nrpt.CheckHealth() == DnsPolicyHealth.Missing,
                        "Normal Stop() sonrası NRPT temizlendi ve bekçi süreç tamamen sonlandı");
                }

                // Stop() sirasinda _policy.Restore() hata verirse bekci CANLI kalmali (once Restore, sonra StopGuardian)!
                var faultable = new FaultableNrptBackendWrapper(nrpt);
                using (var adsFault = new AdBlocker(faultable, 0, upstream, journalDir, false, exePath))
                {
                    adsFault.Start(rules);
                    int gPid = adsFault.GuardianProcessId;
                    faultable.FailNextRestore = true;
                    Throws<InvalidOperationException>(() => adsFault.Stop(),
                        "Restore() hatası yakalandı");
                    Check(adsFault.IsGuardianAlive && adsFault.GuardianProcessId == gPid && adsFault.Pending,
                        "Restore() başarısız olduğunda bekçi süreç canlı bırakıldı (koruma kaybı yok)");

                    faultable.FailNextRestore = false;
                    adsFault.Stop();
                    Check(!adsFault.IsGuardianAlive && !adsFault.Pending,
                        "Restore() ikinci denemede başarılı olduktan sonra bekçi düzenli kapatıldı");
                }

                // OpenProcess basarisiz oldugunda (var olmayan PID) bekci canli NRPT kuralini SILMEMELI ve hata koduyla cikmali.
                nrpt.Apply(rules);
                var badPidPsi = new ProcessStartInfo(exePath,
                    "--koruyucu 99999999 --test-hkcu \"" + hkcuSub + "\" --test-gunluk \"" + journalDir + "\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using (Process badGuard = Process.Start(badPidPsi))
                {
                    badGuard.WaitForExit(3000);
                    Check(badGuard.ExitCode == 3 && nrpt.CheckHealth() == DnsPolicyHealth.Healthy,
                        "OpenProcess başarısız olduğunda bekçi canlı NRPT kuralına dokunmadan hata koduyla (3) çıktı");
                }
                nrpt.Restore();

                // 2) Arka plan STA LifecycleMessagePump: WM_QUERYENDSESSION erken temizlik yapmamali, WM_POWERBROADCAST ve WM_ENDSESSION calismali
                int powerCalls = 0;
                int endSessionCalls = 0;
                using (var pump = new LifecycleMessagePump(
                    delegate { Interlocked.Increment(ref powerCalls); },
                    delegate { Interlocked.Increment(ref endSessionCalls); }))
                {
                    Check(pump.WindowHandle != IntPtr.Zero,
                        "Arka plan STA LifecycleMessagePump penceresi aktif (ana iş parçacığı blokluyken de çalışır)");

                    IntPtr qRes = SendMessageW(pump.WindowHandle, ShutdownMessageForm.WM_QUERYENDSESSION, IntPtr.Zero, IntPtr.Zero);
                    Check(qRes == new IntPtr(1) && endSessionCalls == 0,
                        "WM_QUERYENDSESSION erken temizlik yapmadı (iptal edilen kapanışta koruma bozulmaz)");

                    SendMessageW(pump.WindowHandle, ShutdownMessageForm.WM_POWERBROADCAST,
                        new IntPtr(ShutdownMessageForm.PBT_APMRESUMEAUTOMATIC), IntPtr.Zero);
                    Check(powerCalls == 1,
                        "WM_POWERBROADCAST (PBT_APMRESUMEAUTOMATIC) arka plan STA penceresinde yakalandı");

                    SendMessageW(pump.WindowHandle, ShutdownMessageForm.WM_ENDSESSION, IntPtr.Zero, IntPtr.Zero);
                    Check(endSessionCalls == 0,
                        "İptal edilmiş WM_ENDSESSION (wParam=0) temizlik tetiklemedi");

                    SendMessageW(pump.WindowHandle, ShutdownMessageForm.WM_ENDSESSION, new IntPtr(1), IntPtr.Zero);
                    Check(endSessionCalls == 1,
                        "Gerçek WM_ENDSESSION (wParam=1) zaman sınırlı süreç içi temizliği tetikledi");
                }

                // 3) Karisik [DoH, 192.168.1.1 UDP] listesinde sifir duz metin sizintisi + ozel IP doh_template yalitimi + RFC 5452 havuz tahliyesi
                using (var dohSrv = new LocalTlsDohServer("localhost", 0))
                using (var plainSpy = new AsyncDelayedUdpDnsServer(IPAddress.Loopback, 0))
                using (SystemDnsUpstream mixedUp = SystemDnsUpstream.CreateMixedDohAndUdpForTesting(
                    dohSrv.EndPoint, "localhost", dohSrv.ValidateServerCert, plainSpy.EndPoint))
                using (var sink = new DnsSink(rules, IPAddress.Loopback, 0, mixedUp))
                {
                    var sinkEp = new IPEndPoint(IPAddress.Loopback, sink.Port);

                    // DoH normal calisirken 1 sorgu cozulsun (1 TLS el sikismasi)
                    byte[] okRep = SendDns(sinkEp, false, BuildQuery(0xC001, "ok.discord.com", 1));
                    Check((okRep[3] & 0x0F) == 0 && dohSrv.TlsHandshakes == 1 && plainSpy.QueryCount == 0,
                        "Karışık [DoH, UDP] listesinde sorgu şifreli DoH üzerinden çözüldü");

                    // DoH 503 hata dondurdugunde duz UDP casus sunucuya (modem/ISS) ASLA sorgu sizmamali!
                    dohSrv.ReturnHttp503 = true;
                    byte[] failRep = SendDns(sinkEp, false, BuildQuery(0xC002, "noleak.discord.com", 1));
                    Check((failRep[3] & 0x0F) == 2 && plainSpy.QueryCount == 0,
                        "Karışık [DoH, UDP] listesinde DoH hata verdiğinde düz UDP ucuna hiçbir sorgu sızmadı (SERVFAIL)");
                    dohSrv.ReturnHttp503 = false;

                    // DoH uzerinden RFC 5452 gecersiz yanit donerse baglanti Keep-Alive havuzuna iade edilmeyip kapatilmali!
                    byte[] warmRep = SendDns(sinkEp, false, BuildQuery(0xC003, "warm.discord.com", 1));
                    int hsBeforeSpoof = dohSrv.TlsHandshakes;
                    dohSrv.SpoofWrongQType = true;
                    byte[] spoofRep = SendDns(sinkEp, false, BuildQuery(0xC004, "spoofed-doh.discord.com", 1));
                    dohSrv.SpoofWrongQType = false;
                    byte[] freshRep = SendDns(sinkEp, false, BuildQuery(0xC005, "after-spoof.discord.com", 1));
                    Check((warmRep[3] & 0x0F) == 0 &&
                          (spoofRep[3] & 0x0F) == 2 &&
                          (freshRep[3] & 0x0F) == 0 &&
                          dohSrv.TlsHandshakes == hsBeforeSpoof + 1,
                          "RFC 5452 doğrulaması başarısız olan DoH bağlantısı Keep-Alive havuzuna iade edilmedi, kapatılıp yenilendi");
                }

                // adblock.conf ozel doh_template ozel/yerel modem IP'lerine uygulanmamali; DohFlags != 0 (or. 0x4) taninmali.
                var customSnap = new DohRegistrySnapshot
                {
                    ForceDohFromConfig = true,
                    CustomConfigTemplate = "https://dns.quad9.net/dns-query"
                };
                Check(SystemDnsUpstream.ResolveDohTarget(IPAddress.Parse("192.168.1.1"), null, customSnap) == null &&
                      SystemDnsUpstream.ResolveDohTarget(IPAddress.Parse("10.0.0.1"), null, customSnap) == null &&
                      SystemDnsUpstream.ResolveDohTarget(IPAddress.Parse("172.20.0.1"), null, customSnap) == null &&
                      SystemDnsUpstream.ResolveDohTarget(IPAddress.Parse("169.254.1.1"), null, customSnap) == null &&
                      SystemDnsUpstream.ResolveDohTarget(IPAddress.Parse("fe80::1"), null, customSnap) == null &&
                      SystemDnsUpstream.ResolveDohTarget(IPAddress.Parse("fd00::1"), null, customSnap) == null &&
                      SystemDnsUpstream.ResolveDohTarget(IPAddress.Parse("9.9.9.9"), null, customSnap) != null,
                      "Özel doh_template yerel/özel ağ modem IP'lerine (192.168/10/172.16-31/169.254/fe80/fc00) uygulanmadı");

                string testIfGuid = "{22222222-3333-4444-5555-666666666666}";
                using (RegistryKey ifFlag4 = Registry.CurrentUser.CreateSubKey(
                    hkcuSub + @"\DohCheck\InterfaceSpecificParameters\" + testIfGuid + @"\DohInterfaceSettings\Doh\1.0.0.1"))
                {
                    ifFlag4.SetValue("DohFlags", 4L, RegistryValueKind.QWord);
                }
                DohRegistrySnapshot flag4Snap = DohRegistrySnapshot.ReadFromRegistry(
                    Registry.CurrentUser, hkcuSub + @"\DohCheck", null);
                DohConnectionPool.EndpointTarget cfAlt = SystemDnsUpstream.ResolveDohTarget(
                    IPAddress.Parse("1.0.0.1"), testIfGuid, flag4Snap);
                Check(cfAlt != null && cfAlt.Host == "cloudflare-dns.com",
                    "DohInterfaceSettings altında DohFlags != 0 (0x4) değeriyle bilinen DoH şablonu güvenle seçildi");

                // 4) TCP uzerinden zaman asimina ugrayan 1. sorgunun ardindan gelen 2. sorgunun tamponunun bozulmamasi
                // ve semafor yuvasinin alttaki gorev bitene kadar tutulmasi
                var tcpStallUpstream = new TcpStallThenCorruptUpstream();
                using (var sink = new DnsSink(rules, IPAddress.Loopback, 0, tcpStallUpstream))
                using (var tcpClient = new TcpClient())
                {
                    tcpClient.NoDelay = true;
                    tcpClient.ReceiveTimeout = 4000;
                    tcpClient.SendTimeout = 4000;
                    tcpClient.Connect(new IPEndPoint(IPAddress.Loopback, sink.Port));
                    NetworkStream ns = tcpClient.GetStream();

                    // 1. sorgu: 1200 ms sonunda zaman asimiyla SERVFAIL donmeli, ama arka plandaki gorev hala yasiyor (1600 ms).
                    byte[] q1 = BuildQuery(0xD111, "stalled-first.discord.com", 1);
                    byte[] f1 = new byte[2 + q1.Length];
                    f1[0] = (byte)(q1.Length >> 8);
                    f1[1] = (byte)q1.Length;
                    Buffer.BlockCopy(q1, 0, f1, 2, q1.Length);
                    ns.Write(f1, 0, f1.Length);

                    byte[] lenPrefix1 = ReadExactSync(ns, 2);
                    int rLen1 = (lenPrefix1[0] << 8) | lenPrefix1[1];
                    byte[] rep1 = ReadExactSync(ns, rLen1);

                    // Tam bu anda 1. sorgunun iptal edilmis ama henuz bitmemis I/O gorevi hala semafor yuvasini tutuyor olmali (127)!
                    int slotsRightAfterTimeout = sink.AvailableUpstreamSlots;

                    // Hemen ayni TCP baglantisi uzerinden 2. sorguyu gonder (1. sorgu 1450. ms'de eski tampona 0xFE yazacak!).
                    byte[] q2 = BuildQuery(0xD222, "clean-second.discord.com", 1);
                    byte[] f2 = new byte[2 + q2.Length];
                    f2[0] = (byte)(q2.Length >> 8);
                    f2[1] = (byte)q2.Length;
                    Buffer.BlockCopy(q2, 0, f2, 2, q2.Length);
                    ns.Write(f2, 0, f2.Length);

                    byte[] lenPrefix2 = ReadExactSync(ns, 2);
                    int rLen2 = (lenPrefix2[0] << 8) | lenPrefix2[1];
                    byte[] rep2 = ReadExactSync(ns, rLen2);

                    tcpStallUpstream.FirstQueryFinished.WaitOne(2000);
                    Thread.Sleep(50);

                    Check(rep1[0] == 0xD1 && rep1[1] == 0x11 && (rep1[3] & 0x0F) == 2,
                        "TCP 1. sorgu 1200 ms bütçe sonunda zamanında SERVFAIL döndü");
                    Check(slotsRightAfterTimeout == 127 && sink.AvailableUpstreamSlots == 128,
                        "SemaphoreSlim(128) yuvası zaman aşımı anında erken bırakılmadı, yalnızca görev gerçekten bitince serbest kaldı");
                    Check(rep2[0] == 0xD2 && rep2[1] == 0x22 && (rep2[3] & 0x0F) == 0 &&
                          rep2[rep2.Length - 4] == 93 && rep2[rep2.Length - 1] == 34,
                          "TCP 2. sorgunun yanıt tamponu geciken 1. sorgu tarafından hiç bozulmadan temiz çözüldü");
                }
            }
            finally
            {
                try { Registry.CurrentUser.DeleteSubKeyTree(hkcuSub, false); } catch { }
                try { Directory.Delete(journalDir, true); } catch { }
            }
        }

        private static byte[] ReadExactSync(Stream s, int count)
        {
            byte[] buf = new byte[count];
            int pos = 0;
            while (pos < count)
            {
                int r = s.Read(buf, pos, count - pos);
                if (r <= 0) throw new EndOfStreamException("TCP DNS çerçevesi erken kapandı.");
                pos += r;
            }
            return buf;
        }

        private static void TestPhase31DnscacheRpcProbeAndHaGeZiScope()
        {
            Console.WriteLine("\n[Faz 3.1] Dnscache Etkin RPC Sorgusu ve HaGeZi Alt Alan Adı Kapsam Testi");

            // 1) Canli Windows 11 Dnscache DnsGetPolicyTableInfo salt okunur RPC testi
            bool activeCatchAll;
            bool rpcReadable = NativeNrptPolicy.TryQueryEffectiveLoopbackCatchAll(out activeCatchAll);
            Check(rpcReadable && !activeCatchAll,
                "DnsGetPolicyTableInfo RPC sorgusu yabancı kurallar varken dahi kök yakalayıcı durumunu hatasız okudu");

            // 2) HaGeZi Multi LIGHT gercek kural yapisi: kok doubleclick.net yerine alt alan adlari + googlesyndication.com
            string tmpDir = Path.Combine(Path.GetTempPath(), "etodpx-p31-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            try
            {
                string listFile = Path.Combine(tmpDir, "adblock.txt");
                File.WriteAllLines(listFile, new[]
                {
                    "# HaGeZi Multi LIGHT alt kume kapsam dogrulamasi",
                    "g.doubleclick.net",
                    "static.doubleclick.net",
                    "fls.doubleclick.net",
                    "googlesyndication.com",
                    "criteo.com"
                }, Encoding.UTF8);

                DomainRules hageziSample = DomainRules.Load(listFile, null);
                Check(!hageziSample.Blocks("doubleclick.net") && !hageziSample.Blocks("ad.doubleclick.net"),
                    "HaGeZi alt alan adı kapsamında kök doubleclick.net yanlış pozitif engellenmedi");
                Check(hageziSample.Blocks("static.doubleclick.net") &&
                      hageziSample.Blocks("stats.g.doubleclick.net") &&
                      hageziSample.Blocks("pagead2.googlesyndication.com") &&
                      hageziSample.Blocks("criteo.com"),
                    "HaGeZi kapsamındaki gerçek reklam alan adları ve alt alan adları eksiksiz engellendi");
            }
            finally
            {
                try { Directory.Delete(tmpDir, true); } catch { }
            }

            // 3) Varsayilan HaGeZi Multi PRO ve --guncelle [light | pro | ultimate] kademe cozumlemesi
            Check(BlocklistSettings.DefaultPrimaryUrl ==
                  "https://raw.githubusercontent.com/hagezi/dns-blocklists/main/wildcard/pro-onlydomains.txt" &&
                  BlocklistSettings.DefaultFallbackUrl ==
                  "https://cdn.jsdelivr.net/gh/hagezi/dns-blocklists@latest/wildcard/pro-onlydomains.txt",
                  "Varsayılan --guncelle kaynağı HaGeZi Multi PRO (pro-onlydomains.txt) ve jsDelivr yedeği olarak doğrulandı");

            string tierDir = Path.Combine(Path.GetTempPath(), "etodpx-tiers-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tierDir);
            try
            {
                File.WriteAllText(Path.Combine(tierDir, "adblock.conf"), "min_remote_rules = 5\r\n", Encoding.UTF8);
                var seenUrls = new List<string>();
                bool failRaw = false;

                var tierFetcher = new MockFetcher
                {
                    Handler = delegate(string url, Stream dst, long max)
                    {
                        seenUrls.Add(url);
                        if (failRaw && url.IndexOf("raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase) >= 0)
                            throw new WebException("Birincil yansı kesildi");

                        string body =
                            "# Title: HaGeZi Tier Test\r\n# Version: 2027.0101\r\n# License: GPL-3.0\r\n" +
                            "static.doubleclick.net\r\npagead2.googlesyndication.com\r\ncriteo.com\r\nadsrvr.org\r\ntaboola.com\r\n";
                        byte[] rawBytes = Encoding.UTF8.GetBytes(body);
                        dst.Write(rawBytes, 0, rawBytes.Length);
                        return rawBytes.Length;
                    }
                };

                var tierMgr = new BlocklistManager(tierDir, tierFetcher);

                seenUrls.Clear();
                tierMgr.Update(null);
                Check(seenUrls.Count == 1 && seenUrls[0] == BlocklistSettings.ProPrimaryUrl,
                    "Argümansız --guncelle varsayılan olarak HaGeZi Multi PRO (pro-onlydomains.txt) indirdi");

                seenUrls.Clear();
                tierMgr.Update("light");
                Check(seenUrls.Count == 1 && seenUrls[0] == BlocklistSettings.LightPrimaryUrl,
                    "--guncelle light kademesi light-onlydomains.txt adresine yönlendi");

                seenUrls.Clear();
                tierMgr.Update("pro");
                Check(seenUrls.Count == 1 && seenUrls[0] == BlocklistSettings.ProPrimaryUrl,
                    "--guncelle pro kademesi pro-onlydomains.txt adresine yönlendi");

                seenUrls.Clear();
                failRaw = true;
                BlocklistUpdateResult ultRes = tierMgr.Update("ULTIMATE");
                Check(ultRes.UsedFallbackMirror && seenUrls.Count == 2 &&
                      seenUrls[0] == BlocklistSettings.UltimatePrimaryUrl &&
                      seenUrls[1] == BlocklistSettings.UltimateFallbackUrl,
                      "--guncelle ultimate büyük/küçük harf duyarsız çözüldü ve birincil hatada jsDelivr yedeğine devretti");

                Throws<ArgumentException>(() => tierMgr.Update("bilinmeyen-kademe"),
                    "Geçersiz --guncelle kademe adı ArgumentException ile güvenle reddedildi");
            }
            finally
            {
                try { Directory.Delete(tierDir, true); } catch { }
            }
        }

        // =========================================================================
        // FAZ 4 GUVENLIK SERTLESTIRMESI VE 5.650+ VEKTOR DETERMINISTIK FUZZING
        // =========================================================================

        private static byte[] MutateDeterministicFuzzPacket(Random rng, int index)
        {
            int mode = index % 15;
            switch (mode)
            {
                case 0:
                    // Kesik basliklar (0..16 bayt)
                    {
                        int len = index % 17;
                        byte[] b = new byte[len];
                        rng.NextBytes(b);
                        return b;
                    }
                case 1:
                    // 0xC0 0x0C kendine isaret eden sonsuz sikistirma dongusu
                    return new byte[]
                    {
                        0xAA, 0xBB, 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
                        0xC0, 0x0C, 0x00, 0x01, 0x00, 0x01
                    };
                case 2:
                    // Cok halkali sikistirma isaretcisi dongusu (12 -> 18 -> 12) ve ileri isaretci
                    return new byte[]
                    {
                        0x12, 0x34, 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
                        0x03, (byte)'a', (byte)'d', (byte)'s', 0xC0, 0x16,
                        0x00, 0x01, 0x00, 0x01,
                        0xC0, 0x0C
                    };
                case 3:
                    // 63 bayti asan etiket uzunluklari (64..191)
                    {
                        int badLabel = 64 + (index % 127);
                        byte[] b = new byte[18 + Math.Min(badLabel, 80)];
                        b[0] = 0x22; b[1] = 0x33; b[2] = 0x01; b[5] = 0x01;
                        b[12] = (byte)badLabel;
                        for (int i = 13; i < b.Length - 4; i++) b[i] = (byte)'x';
                        b[b.Length - 3] = 1; b[b.Length - 1] = 1;
                        return b;
                    }
                case 4:
                    // 253 karakteri asan asiri uzun QNAME (5 x 60 = 300 karakter)
                    {
                        using (var ms = new MemoryStream())
                        {
                            ms.Write(new byte[] { 0x31, 0x32, 0x01, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, 0, 12);
                            byte[] seg = Encoding.ASCII.GetBytes(new string('a', 60));
                            for (int s = 0; s < 5; s++)
                            {
                                ms.WriteByte(60);
                                ms.Write(seg, 0, 60);
                            }
                            ms.Write(new byte[] { 0, 0, 1, 0, 1 }, 0, 5);
                            return ms.ToArray();
                        }
                    }
                case 5:
                    // QDCOUNT = 0 veya QDCOUNT = 0xFFFF veya coklu soru
                    {
                        byte[] q = BuildQuery((ushort)index, "ads.fuzz.test", 1);
                        if ((index & 1) == 0) { q[4] = 0; q[5] = 0; }
                        else { q[4] = 0xFF; q[5] = 0xFF; }
                        return q;
                    }
                case 6:
                    // Etiket uzunlugu paket sonunu asan kesik QNAME
                    return new byte[]
                    {
                        0x44, 0x55, 0x01, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0,
                        0x30, (byte)'a', (byte)'b', (byte)'c'
                    };
                case 7:
                    // Ayrilmis genisletilmis etiket tipleri (0x40 ve 0x80)
                    return new byte[]
                    {
                        0x55, 0x66, 0x01, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0,
                        (byte)((index & 1) == 0 ? 0x41 : 0x81), 0x10, 0x00, 0x00, 0x01, 0x00, 0x01
                    };
                case 8:
                    // Etiket icinde NUL, kontrol karakteri veya gomulu nokta '.'
                    {
                        byte[] q = BuildQuery((ushort)index, "bad.fuzz.test", 1);
                        byte[] badChars = { 0x00, 0x1F, 0x20, (byte)'.', 0x7F };
                        q[14] = badChars[index % badChars.Length];
                        return q;
                    }
                case 9:
                    // QR=1 (yanit paketi sorgu portuna gonderiliyor) veya OPCODE != 0
                    {
                        byte[] q = BuildQuery((ushort)index, "ads.fuzz.test", 1);
                        q[2] = (byte)((index & 1) == 0 ? 0x81 : 0x29);
                        return q;
                    }
                case 10:
                    // Gecersiz QCLASS (0, 2, 9999)
                    {
                        byte[] q = BuildQuery((ushort)index, "ads.fuzz.test", 1);
                        q[q.Length - 2] = 0x27;
                        q[q.Length - 1] = 0x0F;
                        return q;
                    }
                case 11:
                    // Gecerli sorgunun rastgele bayt bozulmasi (bit-flip)
                    {
                        byte[] q = BuildQuery((ushort)index, "sub" + (index % 50) + ".ads.fuzz.test", 28);
                        int flips = 1 + (index % 5);
                        for (int f = 0; f < flips; f++)
                        {
                            int pos = rng.Next(0, q.Length);
                            q[pos] ^= (byte)(1 << rng.Next(0, 8));
                        }
                        return q;
                    }
                default:
                    // Tamamen rastgele PRNG paketleri (17 .. 4200 bayt, >4096 ust sinir dahil)
                    {
                        int len = (mode == 14) ? (4097 + (index % 200)) : rng.Next(17, 768);
                        byte[] b = new byte[len];
                        rng.NextBytes(b);
                        return b;
                    }
            }
        }

        private static void TestPhase4SecurityHardeningAndDeterministicFuzzing()
        {
            Console.WriteLine("\n--- 16. Faz 4 Güvenlik Sertleştirmesi ve 5.650+ Vektör Deterministik Fuzzing ---");

            // 1) 5.650+ Deterministik UDP + TCP + Ust Yanit Tel Formati Fuzzing Paketi (Sabit Tohum = 0xE70DF4)
            var rng = new Random(0xE70DF4);
            var rules = new DomainRules(new[]
            {
                "ads.fuzz.test",
                "_telemetry.fuzz.test",
                "!ok.ads.fuzz.test"
            });

            int udpVectors = 0;
            int tcpVectors = 0;
            int upstreamRespVectors = 0;

            using (var mockServer = new MockUpstreamServer(IPAddress.Loopback))
            {
                var mockUp = new LoopbackMockUpstream { Target = mockServer.EndPoint };
                using (var sink = new DnsSink(rules, IPAddress.Loopback, 0, mockUp))
                {
                    var sinkEp = new IPEndPoint(IPAddress.Loopback, sink.Port);

                    // 1A: 4.500 bozuk / sinir / rastgele UDP paketi
                    using (var rawUdp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                    {
                        for (int i = 0; i < 4500; i++)
                        {
                            byte[] pkt = MutateDeterministicFuzzPacket(rng, i);
                            try { rawUdp.SendTo(pkt, 0, pkt.Length, SocketFlags.None, sinkEp); }
                            catch (SocketException) { }
                            udpVectors++;

                            // Her 900 bozuk pakette bir canli sunucunun saglikli yanit verdigini aninda dogrula
                            if ((i + 1) % 900 == 0)
                            {
                                byte[] liveBlocked = SendDns(sinkEp, false, BuildQuery((ushort)(0x6000 + i), "ads.fuzz.test", 1));
                                if ((liveBlocked[3] & 0x0F) != 3 || sink.FailedState)
                                    throw new Exception("UDP fuzz fırtınası sırasında DnsSink yanıt doğruluğu bozuldu (i=" + i + ")");
                            }
                        }
                    }

                    // 1B: 550 bozuk / damla-besleme / kesik / asiri buyuk TCP cercevesi
                    for (int i = 0; i < 550; i++)
                    {
                        byte[] pkt = MutateDeterministicFuzzPacket(rng, i + 10000);
                        try
                        {
                            using (var tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
                            {
                                tcp.NoDelay = true;
                                tcp.LingerState = new LingerOption(true, 0);
                                tcp.Connect(sinkEp);

                                int tcpMode = i % 5;
                                if (tcpMode == 0)
                                {
                                    // Yalnizca 1 bayt gonderip hemen kapat (yarim uzunluk oneki)
                                    tcp.Send(new byte[] { 0x00 });
                                }
                                else if (tcpMode == 1)
                                {
                                    // Uzunluk oneki 300 deyip yalnizca 9 bayt gonderip kapat
                                    byte[] partial = new byte[11];
                                    partial[0] = 0x01; partial[1] = 0x2C;
                                    Buffer.BlockCopy(pkt, 0, partial, 2, Math.Min(9, pkt.Length));
                                    tcp.Send(partial);
                                }
                                else if (tcpMode == 2)
                                {
                                    // > 4096 uzunluk oneki (0xFFFF) veya 0 uzunluk oneki
                                    byte[] hugePrefix = (i & 1) == 0
                                        ? new byte[] { 0xFF, 0xFF, 1, 2, 3, 4 }
                                        : new byte[] { 0x00, 0x00 };
                                    tcp.Send(hugePrefix);
                                }
                                else
                                {
                                    int sendLen = Math.Min(pkt.Length, 4200);
                                    byte[] frame = new byte[2 + sendLen];
                                    frame[0] = (byte)(sendLen >> 8);
                                    frame[1] = (byte)sendLen;
                                    Buffer.BlockCopy(pkt, 0, frame, 2, sendLen);
                                    tcp.Send(frame);
                                }
                            }
                        }
                        catch (SocketException) { }
                        tcpVectors++;
                    }

                    // 1C: 600 bozuk ust sunucu DNS yaniti (RR sikistirma dongusu, ileri isaretci, kesik RDATA)
                    byte[] sampleQuery = BuildQuery(0x7788, "clean.fuzz.test", 1);
                    int qEnd;
                    Check(DnsWireSecurity.TryMeasureQuestionEnd(sampleQuery, sampleQuery.Length, out qEnd),
                        "Fuzz örnek sorgu soru sonu ölçüldü");

                    for (int i = 0; i < 600; i++)
                    {
                        upstreamRespVectors++;
                        using (var ms = new MemoryStream())
                        {
                            ms.Write(sampleQuery, 0, qEnd);
                            byte[] baseHdr = ms.ToArray();
                            ms.Position = 0;
                            baseHdr[2] = 0x81;
                            baseHdr[3] = 0x80;
                            baseHdr[6] = 0; baseHdr[7] = 1; // ANCOUNT = 1
                            ms.Write(baseHdr, 0, baseHdr.Length);

                            int rMode = i % 6;
                            if (rMode == 0)
                            {
                                // RR sahibi kendi ofsetine isaret ediyor (sonsuz dongu: target == cur)
                                ms.WriteByte((byte)(0xC0 | (qEnd >> 8)));
                                ms.WriteByte((byte)(qEnd & 0xFF));
                                ms.Write(new byte[] { 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 1, 2, 3, 4 }, 0, 14);
                            }
                            else if (rMode == 1)
                            {
                                // RR sahibi ileri ofsete isaret ediyor (target > cur)
                                ms.WriteByte(0xC0); ms.WriteByte((byte)(qEnd + 6));
                                ms.Write(new byte[] { 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 1, 2, 3, 4 }, 0, 14);
                            }
                            else if (rMode == 2)
                            {
                                // RDLENGTH = 200 ama yalnizca 4 bayt RDATA var (tasma / kesik RDATA)
                                ms.Write(new byte[] { 0xC0, 0x0C, 0, 1, 0, 1, 0, 0, 0, 60, 0, 200, 1, 2, 3, 4 }, 0, 16);
                            }
                            else if (rMode == 3)
                            {
                                // Kesik RR basligi (yalnizca 5 bayt)
                                ms.Write(new byte[] { 0xC0, 0x0C, 0, 1, 0 }, 0, 5);
                            }
                            else if (rMode == 4)
                            {
                                // ANCOUNT = 4 denmis ama yalnizca 1 gecerli RR var (TC = 0)
                                byte[] badCount = ms.ToArray();
                                badCount[7] = 4;
                                ms.Position = 0;
                                ms.SetLength(0);
                                ms.Write(badCount, 0, badCount.Length);
                                ms.Write(new byte[] { 0xC0, 0x0C, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 1, 2, 3, 4 }, 0, 16);
                            }
                            else
                            {
                                // Rastgele bozulmus RR blogu
                                byte[] tail = new byte[rng.Next(1, 48)];
                                rng.NextBytes(tail);
                                ms.Write(tail, 0, tail.Length);
                            }

                            byte[] corruptedResp = ms.ToArray();
                            bool accepted = DnsWireSecurity.VerifyResponseMatchesQuery(
                                sampleQuery, qEnd, 0x7788, corruptedResp, corruptedResp.Length);
                            if (accepted && rMode <= 4)
                            {
                                throw new Exception("Bozuk RR çerçeveli üst yanıt reddedilmeliydi (rMode=" + rMode + ")");
                            }
                        }
                    }

                    // 5.650 vektor sonrasinda hem UDP hem TCP uzerinden anlik saglikli cozumleme kaniti
                    var postSw = Stopwatch.StartNew();
                    byte[] postUdpBlocked = SendDns(sinkEp, false, BuildQuery(0x9901, "_telemetry.fuzz.test", 1));
                    byte[] postUdpAllowed = SendDns(sinkEp, false, BuildQuery(0x9902, "ok.ads.fuzz.test", 1));
                    byte[] postTcpBlocked = SendDns(sinkEp, true, BuildQuery(0x9903, "ads.fuzz.test", 28));
                    byte[] postTcpAllowed = SendDns(sinkEp, true, BuildQuery(0x9904, "clean.fuzz.test", 1));
                    postSw.Stop();

                    int totalFuzzVectors = udpVectors + tcpVectors + upstreamRespVectors;
                    Check(totalFuzzVectors == 5650 && !sink.FailedState &&
                          (postUdpBlocked[3] & 0x0F) == 3 &&
                          (postUdpAllowed[3] & 0x0F) == 0 &&
                          (postTcpBlocked[3] & 0x0F) == 3 &&
                          (postTcpAllowed[3] & 0x0F) == 0 &&
                          postSw.ElapsedMilliseconds < 500,
                          "5.650 deterministik bozuk UDP/TCP/RR vektörü sıfır çökmeyle karşılandı ve ardışık sorgular anında çözüldü (" +
                          postSw.ElapsedMilliseconds + " ms)");
                }
            }

            // 2) Yavas (drip-feed) bosta bekleyen TCP istemcisinin DnsSink.Dispose() aninda derhal kapatilmasi (< 450 ms)
            using (var sink = new DnsSink(rules, IPAddress.Loopback, 0, null))
            {
                using (var slowClient = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
                {
                    slowClient.Connect(new IPEndPoint(IPAddress.Loopback, sink.Port));
                    slowClient.Send(new byte[] { 0x00 }); // 2 baytlik uzunluk onekinin yalnizca 1 baytini gonderip beklet
                    Thread.Sleep(40);

                    var disposeSw = Stopwatch.StartNew();
                    sink.Dispose();
                    slowClient.ReceiveTimeout = 1000;
                    int eofRead = 0;
                    try { eofRead = slowClient.Receive(new byte[8]); }
                    catch (SocketException) { eofRead = 0; }
                    disposeSw.Stop();

                    Check(eofRead == 0 && disposeSw.ElapsedMilliseconds < 500,
                        "DnsSink.Dispose() yarım kalan yavaş TCP istemcisini 1500 ms beklemeden anında sonlandırdı (" +
                        disposeSw.ElapsedMilliseconds + " ms)");
                }
            }

            // 3) DoH Keep-Alive Bayat Baglanti Seffaf Tek Tekrar (Single Retry) + Refresh() Havuz Tahliyesi
            using (var dohServer = new LocalTlsDohServer("doh.hardening.test", 0))
            using (SystemDnsUpstream dohUp = SystemDnsUpstream.CreateCustomDohForTesting(
                dohServer.EndPoint, "doh.hardening.test", "/dns-query", dohServer.ValidateServerCert))
            using (var sink = new DnsSink(rules, IPAddress.Loopback, 0, dohUp))
            {
                var sinkEp = new IPEndPoint(IPAddress.Loopback, sink.Port);

                // Ilk sorgu havuzu isitir (1 TLS el sikismasi, havuzda 1 bosta baglanti)
                byte[] r1 = SendDns(sinkEp, false, BuildQuery(0xA101, "warm.example.com", 1));
                Check((r1[3] & 0x0F) == 0 && dohServer.TlsHandshakes == 1 && dohUp.IdleDohConnectionCount == 1,
                    "DoH havuzu ısıtıldı (1 TLS el sıkışması, havuzda 1 sıcak soket)");

                // Sunucu tarafinda bosta kalan Keep-Alive soketini aniden kapat -> sonraki sorgu SERVFAIL donmemeli, taze TLS ile tek tekrar yapmali!
                dohServer.DropActiveConnections();
                Thread.Sleep(30);
                byte[] r2 = SendDns(sinkEp, false, BuildQuery(0xA102, "afterdrop.example.com", 1));
                Check((r2[3] & 0x0F) == 0 && dohServer.TlsHandshakes == 2 && dohUp.IdleDohConnectionCount == 1,
                    "Bayat Keep-Alive soketi kapandığında SERVFAIL dönmeden taze TLS bağlantısıyla şeffaf tek tekrar başarılı");

                // Coklu sicak soket senaryosu: havuzda birden fazla (8 adet) sicak TLS soketi varken sunucu TUMUNU ayni anda kapatsa bile
                // eszamanli gelen 16 sorgunun tamami (attempt==1'de baska bayat soket cekmeden) taze TLS ile %100 basarili donmeli!
                dohServer.DelayMs = 15;
                var warmTasks = new Task[8];
                for (int w = 0; w < 8; w++)
                {
                    int wi = w;
                    warmTasks[w] = Task.Run(delegate
                    {
                        SendDns(sinkEp, false, BuildQuery((ushort)(0xA200 + wi), "pool" + wi + ".example.com", 1));
                    });
                }
                Task.WaitAll(warmTasks);
                dohServer.DelayMs = 0;
                Check(dohUp.IdleDohConnectionCount >= 4,
                    "DoH havuzunda çoklu sıcak TLS bağlantısı oluşturuldu (" + dohUp.IdleDohConnectionCount + " adet)");

                dohServer.DropActiveConnections();
                Thread.Sleep(30);

                int multiDropOk = 0;
                var burstAfterDrop = new Task[16];
                for (int b = 0; b < 16; b++)
                {
                    int bi = b;
                    burstAfterDrop[b] = Task.Run(delegate
                    {
                        byte[] rb = SendDns(sinkEp, false, BuildQuery((ushort)(0xA300 + bi), "recover" + bi + ".example.com", 1));
                        if (rb != null && rb.Length >= 12 && (rb[3] & 0x0F) == 0)
                            Interlocked.Increment(ref multiDropOk);
                    });
                }
                Task.WaitAll(burstAfterDrop);
                Check(multiDropOk == 16,
                    "Havuzdaki tüm sıcak TLS soketleri sunucu tarafından aynı anda kapatıldığında 16/16 eşzamanlı sorgu sıfır SERVFAIL ile kurtarıldı");

                // Uyku-uyanma / ag gecisi (Refresh) cagrildiginda havuzdaki bayat soketler aninda tahliye edilmeli
                dohUp.Refresh();
                Check(dohUp.IdleDohConnectionCount == 0,
                    "SystemDnsUpstream.Refresh() uyku/ağ geçişinde havuzdaki bayat TLS soketlerini derhal temizledi");
            }

            // 4) DoH HTTP Smuggling (Transfer-Encoding + Content-Length birlikte) ve 0x7FFFFFFF Chunk Integer Overflow Savunmasi
            using (var cert = new EphemeralTlsCertificate("smuggle.doh.test"))
            using (var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
            {
                listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                listener.Listen(8);
                var ep = (IPEndPoint)listener.LocalEndPoint;
                string thumb = cert.Certificate.Thumbprint;
                int mode = 0;

                var srvThread = new Thread(delegate()
                {
                    for (int k = 0; k < 2; k++)
                    {
                        Socket cli = null;
                        try
                        {
                            cli = listener.Accept();
                            using (var ns = new NetworkStream(cli, true))
                            using (var ssl = new System.Net.Security.SslStream(ns, false))
                            {
                                ssl.AuthenticateAsServer(cert.Certificate, false, System.Security.Authentication.SslProtocols.Tls12, false);
                                byte[] reqBuf = new byte[1024];
                                ssl.Read(reqBuf, 0, reqBuf.Length);

                                string rawResp;
                                if (Volatile.Read(ref mode) == 0)
                                {
                                    // Hem Transfer-Encoding: chunked hem Content-Length iceren celiskili yanit
                                    rawResp =
                                        "HTTP/1.1 200 OK\r\n" +
                                        "Content-Type: application/dns-message\r\n" +
                                        "Content-Length: 33\r\n" +
                                        "Transfer-Encoding: chunked\r\n\r\n" +
                                        "0\r\n\r\n";
                                }
                                else
                                {
                                    // Ilk parca 10 bayt (totalBody=10), ikinci parca 7fffffff (10 + 0x7FFFFFFF isaretli int tasmasini tetikler)
                                    rawResp =
                                        "HTTP/1.1 200 OK\r\n" +
                                        "Content-Type: application/dns-message\r\n" +
                                        "Transfer-Encoding: chunked\r\n\r\n" +
                                        "a\r\n0123456789\r\n" +
                                        "7fffffff\r\nABCD";
                                }
                                byte[] outBytes = Encoding.ASCII.GetBytes(rawResp);
                                ssl.Write(outBytes, 0, outBytes.Length);
                                ssl.Flush();
                            }
                        }
                        catch
                        {
                            if (cli != null) { try { cli.Close(); } catch { } }
                        }
                    }
                }) { IsBackground = true };
                srvThread.Start();

                using (SystemDnsUpstream badDoh = SystemDnsUpstream.CreateCustomDohForTesting(
                    ep, "smuggle.doh.test", "/dns-query",
                    delegate(object s, System.Security.Cryptography.X509Certificates.X509Certificate c,
                             System.Security.Cryptography.X509Certificates.X509Chain ch,
                             System.Net.Security.SslPolicyErrors err)
                    {
                        return c != null && string.Equals(new System.Security.Cryptography.X509Certificates.X509Certificate2(c).Thumbprint, thumb, StringComparison.OrdinalIgnoreCase);
                    }))
                {
                    byte[] q = BuildQuery(0xB201, "example.com", 1);
                    byte[] respBuf = new byte[4096];

                    Volatile.Write(ref mode, 0);
                    int lenSmuggle = badDoh.Forward(q, q.Length, false, respBuf);
                    Check(lenSmuggle == 0 && badDoh.IdleDohConnectionCount == 0,
                        "Hem Transfer-Encoding hem Content-Length taşıyan çelişkili DoH yanıtı reddedildi ve havuzdan atıldı");

                    Volatile.Write(ref mode, 1);
                    int lenOverflow = badDoh.Forward(q, q.Length, false, respBuf);
                    Check(lenOverflow == 0 && badDoh.IdleDohConnectionCount == 0,
                        "Chunked 0x7FFFFFFF tam sayı taşması girişimi istisnasız reddedildi ve havuzdan atıldı");
                }
            }

            // 5) Captive Portal (HTTP 200 OK HTML / Yorumlu HTML / JSON / Kesik Liste) ve Karisik Kural Fuzzing Korumasi
            string cpDir = Path.Combine(Path.GetTempPath(), "etodpx-cp-fuzz-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(cpDir);
            try
            {
                string origBlockText = "keep.working.ads.test\r\nsecond.working.ads.test\r\n";
                string origAllowText = "safe.keep.working.ads.test\r\n";
                File.WriteAllText(Path.Combine(cpDir, "adblock.txt"), origBlockText, new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(cpDir, "allowlist.txt"), origAllowText, new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(cpDir, "adblock.conf"), "min_remote_rules = 50\r\n", new UTF8Encoding(false));

                string[] captivePayloads =
                {
                    "<!DOCTYPE html><html><body>Wi-Fi Giris</body></html>",
                    "<!-- Captive Portal Redirect -->\r\n<html><head><title>Login</title></head></html>",
                    "\uFEFF   <script>window.location='http://10.0.0.1/login';</script>",
                    "# Gateway Proxy Notice\n<html><body>Please authenticate</body></html>",
                    "{\"error\":\"captive_portal\",\"login_url\":\"https://portal.local\"}",
                    "[{\"domain\":\"ads.test\"}]",
                    "<meta http-equiv=\"refresh\" content=\"0;url=http://portal.lan\">",
                    "good1.ads.test\0binary_corruption\0good2.ads.test",
                    "too.few.rules1.test\r\ntoo.few.rules2.test\r\n"
                };

                string currentPayload = captivePayloads[0];
                var cpFetcher = new MockFetcher
                {
                    Handler = delegate(string url, Stream dst, long max)
                    {
                        byte[] bytes = Encoding.UTF8.GetBytes(currentPayload);
                        dst.Write(bytes, 0, bytes.Length);
                        return bytes.Length;
                    }
                };

                var cpMgr = new BlocklistManager(cpDir, cpFetcher);
                int rejectedCount = 0;
                for (int i = 0; i < captivePayloads.Length; i++)
                {
                    currentPayload = captivePayloads[i];
                    try
                    {
                        cpMgr.Update("https://mirror.example.test/list.txt");
                    }
                    catch (InvalidDataException)
                    {
                        rejectedCount++;
                    }
                }

                string afterBlockText = File.ReadAllText(Path.Combine(cpDir, "adblock.txt"), Encoding.UTF8);
                string afterAllowText = File.ReadAllText(Path.Combine(cpDir, "allowlist.txt"), Encoding.UTF8);
                string notice;
                DomainRules intactRules = cpMgr.LoadRules(out notice);

                Check(rejectedCount == captivePayloads.Length &&
                      afterBlockText == origBlockText &&
                      afterAllowText == origAllowText &&
                      intactRules.Blocks("sub.keep.working.ads.test") &&
                      !intactRules.Blocks("safe.keep.working.ads.test"),
                      "9/9 Captive Portal (HTML/yorum/script/JSON/ikili/eksik) yanıtı reddedildi; çalışan adblock.txt ve allowlist.txt bayt bayt korundu");

                // UTF-8 BOM, karisik satir sonlari (\r, \n, \r\n), sonda nokta, hosts ve wildcard uc durum ayristirmasi
                string mixedPath = Path.Combine(cpDir, "mixed-fuzz.txt");
                var mixedSb = new StringBuilder();
                mixedSb.Append('\uFEFF');
                mixedSb.Append("  UPPER.CASE.ADS.TEST.  \r");
                mixedSb.Append("0.0.0.0   hosts-entry.ads.test. # satir sonu yorumu\n");
                mixedSb.Append("*.WildCard.Ads.Test\r\n");
                mixedSb.Append("||adblock-syntax.ads.test^\n");
                mixedSb.Append(new string('z', 64) + ".invalidlabel.test\r\n");
                mixedSb.Append(new string('a', 260) + ".com\r\n");
                for (int k = 0; k < 200; k++)
                    mixedSb.Append("fuzz-rule-" + k.ToString(CultureInfo.InvariantCulture) + ".edge.test\n");

                File.WriteAllText(mixedPath, mixedSb.ToString(), new UTF8Encoding(true));
                DomainRules mixedRules = DomainRules.Load(mixedPath, Path.Combine(cpDir, "allowlist.txt"));
                Check(mixedRules.Blocks("sub.upper.case.ads.test") &&
                      mixedRules.Blocks("hosts-entry.ads.test") &&
                      mixedRules.Blocks("deep.wildcard.ads.test") &&
                      mixedRules.Blocks("adblock-syntax.ads.test") &&
                      mixedRules.BlockCount == 204,
                      "UTF-8 BOM, karışık satır sonları (CR/LF/CRLF), sonda nokta, hosts, wildcard ve sınır dışı etiket ayrıştırması hatasız");
            }
            finally
            {
                try { Directory.Delete(cpDir, true); } catch { }
            }
        }

        // =========================================================================
        // 17. GERCEK CONHOST.EXE FONT, WRITECONSOLEW VE 7x53 EKRAN TAMPONU DOGULAMASI
        // =========================================================================

        private static class ConhostBufferVerifier
        {
            private const uint CREATE_NEW_CONSOLE = 0x00000010u;
            private const uint STARTF_USESHOWWINDOW = 0x00000001u;
            private const uint STARTF_USECOUNTCHARS = 0x00000008u;
            private const short SW_HIDE = 0;
            private const uint GENERIC_READ_WRITE = 0xC0000000u;
            private const uint FILE_SHARE_READ_WRITE = 0x00000003u;
            private const uint OPEN_EXISTING = 3u;
            private const ushort KEY_EVENT = 0x0001;
            private const uint CONSOLE_FONT_INFOEX_SIZE = 84u;

            [StructLayout(LayoutKind.Sequential)]
            internal struct COORD
            {
                public short X;
                public short Y;
            }

            [StructLayout(LayoutKind.Sequential)]
            internal struct SMALL_RECT
            {
                public short Left;
                public short Top;
                public short Right;
                public short Bottom;
            }

            [StructLayout(LayoutKind.Sequential)]
            internal struct CONSOLE_SCREEN_BUFFER_INFO
            {
                public COORD dwSize;
                public COORD dwCursorPosition;
                public ushort wAttributes;
                public SMALL_RECT srWindow;
                public COORD dwMaximumWindowSize;
            }

            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            internal struct CONSOLE_FONT_INFOEX
            {
                public uint cbSize;
                public uint nFont;
                public COORD dwFontSize;
                public uint FontFamily;
                public uint FontWeight;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
                public string FaceName;
            }

            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            internal struct KEY_EVENT_RECORD
            {
                public int bKeyDown;
                public ushort wRepeatCount;
                public ushort wVirtualKeyCode;
                public ushort wVirtualScanCode;
                public char UnicodeChar;
                public uint dwControlKeyState;
            }

            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            internal struct INPUT_RECORD
            {
                public ushort EventType;
                public KEY_EVENT_RECORD KeyEvent;
            }

            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            private struct STARTUPINFOW
            {
                public int cb;
                public string lpReserved;
                public string lpDesktop;
                public string lpTitle;
                public int dwX;
                public int dwY;
                public int dwXSize;
                public int dwYSize;
                public int dwXCountChars;
                public int dwYCountChars;
                public int dwFillAttribute;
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

            [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
            internal static extern IntPtr CreateFileW(
                string lpFileName,
                uint dwDesiredAccess,
                uint dwShareMode,
                IntPtr lpSecurityAttributes,
                uint dwCreationDisposition,
                uint dwFlagsAndAttributes,
                IntPtr hTemplateFile);

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            internal static extern bool CloseHandle(IntPtr hObject);

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            internal static extern uint GetConsoleOutputCP();

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            internal static extern bool SetConsoleOutputCP(uint wCodePageID);

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            internal static extern bool GetCurrentConsoleFontEx(
                IntPtr hConsoleOutput,
                [MarshalAs(UnmanagedType.Bool)] bool bMaximumWindow,
                ref CONSOLE_FONT_INFOEX lpConsoleCurrentFontEx);

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            internal static extern bool SetCurrentConsoleFontEx(
                IntPtr hConsoleOutput,
                [MarshalAs(UnmanagedType.Bool)] bool bMaximumWindow,
                ref CONSOLE_FONT_INFOEX lpConsoleCurrentFontEx);

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            internal static extern bool GetConsoleScreenBufferInfo(
                IntPtr hConsoleOutput,
                out CONSOLE_SCREEN_BUFFER_INFO lpConsoleScreenBufferInfo);

            [DllImport("kernel32.dll", EntryPoint = "ReadConsoleOutputCharacterW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
            internal static extern bool ReadConsoleOutputCharacterW(
                IntPtr hConsoleOutput,
                [Out] char[] lpCharacter,
                uint nLength,
                COORD dwReadCoord,
                out uint lpNumberOfCharsRead);

            [DllImport("kernel32.dll", EntryPoint = "WriteConsoleInputW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
            internal static extern bool WriteConsoleInputW(
                IntPtr hConsoleInput,
                [In] INPUT_RECORD[] lpBuffer,
                uint nLength,
                out uint lpNumberOfEventsWritten);

            internal static int LaunchHiddenRealConhostProbe(string selfExePath, string resultFilePath, int timeoutMs)
            {
                var si = new STARTUPINFOW();
                si.cb = Marshal.SizeOf(typeof(STARTUPINFOW));
                si.dwFlags = STARTF_USESHOWWINDOW | STARTF_USECOUNTCHARS;
                si.wShowWindow = SW_HIDE;
                si.dwXCountChars = 120;
                si.dwYCountChars = 30;

                var cmd = new StringBuilder();
                cmd.Append('"').Append(selfExePath).Append("\" --probe-conhost \"").Append(resultFilePath).Append('"');

                PROCESS_INFORMATION pi;
                if (!CreateProcessW(
                    selfExePath,
                    cmd,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    CREATE_NEW_CONSOLE,
                    IntPtr.Zero,
                    Path.GetDirectoryName(selfExePath),
                    ref si,
                    out pi))
                {
                    throw new InvalidOperationException("conhost probe CreateProcessW başarısız: " + Marshal.GetLastWin32Error());
                }

                CloseHandle(pi.hThread);
                try
                {
                    uint waitRc = WaitForSingleObject(pi.hProcess, (uint)timeoutMs);
                    if (waitRc != 0u)
                    {
                        TerminateProcess(pi.hProcess, 1u);
                        throw new TimeoutException("Gerçek conhost.exe ekran tamponu yoklaması zaman aşımına uğradı.");
                    }
                    uint exitCode;
                    if (!GetExitCodeProcess(pi.hProcess, out exitCode))
                        return -1;
                    return (int)exitCode;
                }
                finally
                {
                    CloseHandle(pi.hProcess);
                }
            }

            internal static int ExecuteProbeInsideRealConhost(string resultFilePath)
            {
                IntPtr hOut = IntPtr.Zero;
                IntPtr hIn = IntPtr.Zero;
                Process termProc = null;

                try
                {
                    hOut = CreateFileW("CONOUT$", GENERIC_READ_WRITE, FILE_SHARE_READ_WRITE, IntPtr.Zero, OPEN_EXISTING, 0u, IntPtr.Zero);
                    hIn = CreateFileW("CONIN$", GENERIC_READ_WRITE, FILE_SHARE_READ_WRITE, IntPtr.Zero, OPEN_EXISTING, 0u, IntPtr.Zero);
                    if (hOut == IntPtr.Zero || hOut == new IntPtr(-1) || hIn == IntPtr.Zero || hIn == new IntPtr(-1))
                        throw new IOException("CONOUT$ veya CONIN$ açılamadı.");

                    // Klasik Turkce Windows PowerShell / conhost bozuk baslangic durumunu zorla:
                    // OEM CP857 + Raster "Terminal" 8x12 fontu!
                    SetConsoleOutputCP(857u);
                    var rasterFont = new CONSOLE_FONT_INFOEX();
                    rasterFont.cbSize = CONSOLE_FONT_INFOEX_SIZE;
                    rasterFont.nFont = 0u;
                    rasterFont.dwFontSize = new COORD { X = 8, Y = 12 };
                    rasterFont.FontFamily = 48u; // Raster / TMPF_TRUETYPE biti kapali
                    rasterFont.FontWeight = 400u;
                    rasterFont.FaceName = "Terminal";
                    SetCurrentConsoleFontEx(hOut, false, ref rasterFont);

                    // etodpx-terminal.exe --izole surecini YONLENDIRILMEMIS olarak ayni gercek conhost.exe icinde baslat
                    string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                    string termExe = Path.Combine(baseDir, "etodpx-terminal.exe");
                    var psi = new ProcessStartInfo(termExe, "--izole")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = false,
                        RedirectStandardInput = false,
                        RedirectStandardOutput = false,
                        RedirectStandardError = false,
                        WorkingDirectory = baseDir
                    };

                    termProc = Process.Start(psi);
                    if (termProc == null)
                        throw new InvalidOperationException("etodpx-terminal.exe başlatılamadı.");

                    // Ekran tamponunda "ETODPX" ve "Q Çıkış" belirene dek ReadConsoleOutputCharacterW ile bekle
                    int winCols = 0, winRows = 0, titleRow = -1, barCol = -1;
                    string[] viewportRows = null;
                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < 4000)
                    {
                        viewportRows = CaptureVisibleViewport(hOut, out winCols, out winRows);
                        if (TryLocateBlock(viewportRows, out titleRow, out barCol))
                        {
                            if (titleRow + 6 < viewportRows.Length &&
                                viewportRows[titleRow + 6].IndexOf("Çıkış", StringComparison.Ordinal) >= 0)
                            {
                                break;
                            }
                        }
                        titleRow = -1;
                        Thread.Sleep(40);
                    }

                    if (titleRow < 0 || barCol < 0 || viewportRows == null)
                        throw new InvalidOperationException("conhost.exe ekran tamponunda 7x53 ETODPX bloğu bulunamadı.");

                    var activeFont = new CONSOLE_FONT_INFOEX();
                    activeFont.cbSize = CONSOLE_FONT_INFOEX_SIZE;
                    bool fontReadOk = GetCurrentConsoleFontEx(hOut, false, ref activeFont);
                    uint activeCp = GetConsoleOutputCP();

                    string r1 = SliceCols(viewportRows[titleRow + 0], barCol, 53).TrimEnd();
                    string r2 = SliceCols(viewportRows[titleRow + 1], barCol, 53).TrimEnd();
                    string r3 = SliceCols(viewportRows[titleRow + 2], barCol, 53);
                    string r4 = SliceCols(viewportRows[titleRow + 3], barCol, 53).TrimEnd();
                    string r5 = SliceCols(viewportRows[titleRow + 4], barCol, 53);
                    string r6 = SliceCols(viewportRows[titleRow + 5], barCol, 53).TrimEnd();
                    string r7 = SliceCols(viewportRows[titleRow + 6], barCol, 53);

                    // Gercek konsol girdi tamponuna (CONIN$) '1' tusu gonder -> DPI ACIK ve ░░░░░░██ olmali
                    SendKeyChar(hIn, '1', 0x31);
                    string r3AfterToggle = string.Empty;
                    sw.Restart();
                    while (sw.ElapsedMilliseconds < 2500)
                    {
                        int wc, wr;
                        string[] updated = CaptureVisibleViewport(hOut, out wc, out wr);
                        if (titleRow + 2 < updated.Length)
                        {
                            string candidate = SliceCols(updated[titleRow + 2], barCol, 53);
                            if (candidate.IndexOf("AÇIK", StringComparison.Ordinal) >= 0)
                            {
                                r3AfterToggle = candidate;
                                break;
                            }
                        }
                        Thread.Sleep(30);
                    }

                    // 'q' tusu gonderip temiz cikisi ve eski kod sayfasi geri yuklemesini dogrula
                    SendKeyChar(hIn, 'q', 0x51);
                    bool exited = termProc.WaitForExit(4000);
                    if (!exited)
                    {
                        try { termProc.Kill(); } catch { }
                    }
                    int termExit = exited ? termProc.ExitCode : -99;
                    uint restoredCp = GetConsoleOutputCP();

                    var report = new[]
                    {
                        "font_ok=" + (fontReadOk ? "1" : "0"),
                        "font_face=" + (activeFont.FaceName ?? string.Empty),
                        "font_family=" + activeFont.FontFamily.ToString(CultureInfo.InvariantCulture),
                        "font_y=" + activeFont.dwFontSize.Y.ToString(CultureInfo.InvariantCulture),
                        "active_cp=" + activeCp.ToString(CultureInfo.InvariantCulture),
                        "restored_cp=" + restoredCp.ToString(CultureInfo.InvariantCulture),
                        "win_cols=" + winCols.ToString(CultureInfo.InvariantCulture),
                        "win_rows=" + winRows.ToString(CultureInfo.InvariantCulture),
                        "top_pad=" + titleRow.ToString(CultureInfo.InvariantCulture),
                        "left_pad=" + barCol.ToString(CultureInfo.InvariantCulture),
                        "term_exit=" + termExit.ToString(CultureInfo.InvariantCulture),
                        "row1=" + r1,
                        "row2=" + r2,
                        "row3=" + r3,
                        "row4=" + r4,
                        "row5=" + r5,
                        "row6=" + r6,
                        "row7=" + r7,
                        "row3_on=" + r3AfterToggle
                    };
                    File.WriteAllLines(resultFilePath, report, new UTF8Encoding(false));
                    return 0;
                }
                catch (Exception ex)
                {
                    try { File.WriteAllText(resultFilePath, "error=" + ex.Message, new UTF8Encoding(false)); }
                    catch { }
                    return 1;
                }
                finally
                {
                    if (termProc != null)
                    {
                        try { if (!termProc.HasExited) termProc.Kill(); } catch { }
                        termProc.Dispose();
                    }
                    if (hIn != IntPtr.Zero && hIn != new IntPtr(-1)) CloseHandle(hIn);
                    if (hOut != IntPtr.Zero && hOut != new IntPtr(-1)) CloseHandle(hOut);
                }
            }

            private static string[] CaptureVisibleViewport(IntPtr hOut, out int winCols, out int winRows)
            {
                CONSOLE_SCREEN_BUFFER_INFO csbi;
                if (!GetConsoleScreenBufferInfo(hOut, out csbi))
                    throw new IOException("GetConsoleScreenBufferInfo başarısız.");

                winCols = csbi.srWindow.Right - csbi.srWindow.Left + 1;
                winRows = csbi.srWindow.Bottom - csbi.srWindow.Top + 1;
                var rows = new string[winRows];
                char[] lineBuf = new char[winCols];

                for (int r = 0; r < winRows; r++)
                {
                    uint readCount;
                    var coord = new COORD
                    {
                        X = csbi.srWindow.Left,
                        Y = (short)(csbi.srWindow.Top + r)
                    };
                    if (ReadConsoleOutputCharacterW(hOut, lineBuf, (uint)winCols, coord, out readCount) && readCount > 0)
                        rows[r] = new string(lineBuf, 0, (int)readCount);
                    else
                        rows[r] = string.Empty;
                }
                return rows;
            }

            private static bool TryLocateBlock(string[] rows, out int titleRow, out int barCol)
            {
                titleRow = -1;
                barCol = -1;
                if (rows == null) return false;
                for (int r = 0; r < rows.Length; r++)
                {
                    int idx = rows[r].IndexOf("\u2502  ETODPX", StringComparison.Ordinal);
                    if (idx >= 0)
                    {
                        titleRow = r;
                        barCol = idx;
                        return true;
                    }
                }
                return false;
            }

            private static string SliceCols(string row, int startCol, int count)
            {
                if (string.IsNullOrEmpty(row) || startCol >= row.Length)
                    return string.Empty;
                int avail = Math.Min(count, row.Length - startCol);
                return row.Substring(startCol, avail);
            }

            private static void SendKeyChar(IntPtr hIn, char ch, ushort vk)
            {
                var recs = new INPUT_RECORD[2];
                recs[0].EventType = KEY_EVENT;
                recs[0].KeyEvent = new KEY_EVENT_RECORD
                {
                    bKeyDown = 1,
                    wRepeatCount = 1,
                    wVirtualKeyCode = vk,
                    wVirtualScanCode = 0,
                    UnicodeChar = ch,
                    dwControlKeyState = 0u
                };
                recs[1].EventType = KEY_EVENT;
                recs[1].KeyEvent = new KEY_EVENT_RECORD
                {
                    bKeyDown = 0,
                    wRepeatCount = 1,
                    wVirtualKeyCode = vk,
                    wVirtualScanCode = 0,
                    UnicodeChar = ch,
                    dwControlKeyState = 0u
                };
                uint written;
                WriteConsoleInputW(hIn, recs, 2u, out written);
            }
        }

        private static int RunConhostProbeChild(string resultFilePath)
        {
            return ConhostBufferVerifier.ExecuteProbeInsideRealConhost(resultFilePath);
        }

        private static void TestRealConhostFontWriteConsoleWAnd7x53Buffer()
        {
            Console.WriteLine("\n--- 17. Gerçek conhost.exe (CP857 + Raster -> TrueType), WriteConsoleW ve 7x53 Ekran Tamponu ---");

            string selfExe = System.Reflection.Assembly.GetExecutingAssembly().Location;
            string resultFile = Path.Combine(Path.GetTempPath(), "etodpx-conhost-probe-" + Guid.NewGuid().ToString("N") + ".txt");

            try
            {
                int rc = ConhostBufferVerifier.LaunchHiddenRealConhostProbe(selfExe, resultFile, 12000);
                Check(rc == 0 && File.Exists(resultFile),
                    "Gerçek yönlendirilmemiş conhost.exe ekran tamponu yoklayıcısı tamamlandı");

                var map = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (string line in File.ReadAllLines(resultFile, Encoding.UTF8))
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0)
                        map[line.Substring(0, eq)] = line.Substring(eq + 1);
                }

                if (map.ContainsKey("error"))
                    throw new Exception("conhost yoklama hatası: " + map["error"]);

                uint fontFamily = uint.Parse(map["font_family"], CultureInfo.InvariantCulture);
                int fontY = int.Parse(map["font_y"], CultureInfo.InvariantCulture);
                string fontFace = map["font_face"];
                uint activeCp = uint.Parse(map["active_cp"], CultureInfo.InvariantCulture);
                uint restoredCp = uint.Parse(map["restored_cp"], CultureInfo.InvariantCulture);
                int winCols = int.Parse(map["win_cols"], CultureInfo.InvariantCulture);
                int winRows = int.Parse(map["win_rows"], CultureInfo.InvariantCulture);
                int topPad = int.Parse(map["top_pad"], CultureInfo.InvariantCulture);
                int leftPad = int.Parse(map["left_pad"], CultureInfo.InvariantCulture);
                int termExit = int.Parse(map["term_exit"], CultureInfo.InvariantCulture);

                Check((fontFamily & 0x04u) != 0u &&
                      !string.Equals(fontFace, "Terminal", StringComparison.OrdinalIgnoreCase) &&
                      (fontFace.IndexOf("Cascadia", StringComparison.OrdinalIgnoreCase) >= 0 ||
                       fontFace.IndexOf("Consolas", StringComparison.OrdinalIgnoreCase) >= 0 ||
                       fontFace.IndexOf("Lucida", StringComparison.OrdinalIgnoreCase) >= 0) &&
                      fontY == 20 && activeCp == 65001u && restoredCp == 857u,
                      "conhost.exe Raster (Terminal/CP857) durumundan otomatik TrueType (" + fontFace + ", Y=" + fontY + ", CP=65001) fonta geçti ve çıkışta CP857 geri yüklendi");

                int expectedTop = Math.Max(2, (winRows - 7) / 2);
                int expectedLeft = Math.Max(4, (winCols - 53) / 2);
                Check(topPad == expectedTop && leftPad == expectedLeft,
                    "7x53 blok konsol penceresinde yatay ve dikey ortalandı (win=" + winCols + "x" + winRows + ", top=" + topPad + ", left=" + leftPad + ")");

                Check(map["row1"] == "\u2502  ETODPX" &&
                      map["row2"] == "\u2502" &&
                      map["row4"] == "\u2502" &&
                      map["row6"] == "\u2502",
                      "ReadConsoleOutputCharacterW: Başlık (│  ETODPX) ve 1 ile 2 rozetlerini ayıran boş │ omurga satırı doğrulandı");

                string expectedRow3Off = "\u2502   1   DPI                         KAPALI   \u2588\u2588\u2591\u2591\u2591\u2591\u2591\u2591";
                string expectedRow5Off = "\u2502   2   DNS AdBlocker               KAPALI   \u2588\u2588\u2591\u2591\u2591\u2591\u2591\u2591";
                string expectedRow7    = "\u2502  1 Aç/Kapat    2 Aç/Kapat    B Arka Plan    Q Çıkış";
                string expectedRow3On  = "\u2502   1   DPI                           AÇIK   \u2591\u2591\u2591\u2591\u2591\u2591\u2588\u2588";

                Check(map["row3"] == expectedRow3Off &&
                      map["row5"] == expectedRow5Off &&
                      map["row7"] == expectedRow7 &&
                      map["row3"].Length == 53 &&
                      map["row5"].Length == 53 &&
                      map["row7"].Length == 53,
                      "ReadConsoleOutputCharacterW: │, ██, ░░, Aç/Kapat ve Çıkış karakterleri sıfır bozulmayla ve tam 53 sütun hizasıyla yazıldı");

                Check(map["row3_on"] == expectedRow3On && termExit == 0,
                      "Gerçek conhost.exe içinde etkileşimli '1' geçişi (AÇIK   ░░░░░░██) ve 'q' temiz çıkışı doğrulandı");
            }
            finally
            {
                if (File.Exists(resultFile))
                {
                    try { File.Delete(resultFile); } catch { }
                }
            }
        }

        private static int Main(string[] args)
        {
            if (args != null && args.Length == 2 && args[0] == "--probe-conhost")
            {
                return RunConhostProbeChild(args[1]);
            }

            Console.OutputEncoding = Encoding.UTF8;
            try
            {
                Console.WriteLine("EtoDPX Next — Faz 2, 2.1 & 2.2 Üretim Sertleştirme Test Paketi");
                Console.WriteLine("==============================================================");

                TestScale100kAnd500k();
                TestNormalizationIdnFormatsAndBoundaries();
                TestLiveDnsForwardingUdpTcpIpv4Ipv6();
                TestConcurrentQueriesAndHotReload();
                TestMalformedAndOversizedDnsMessages();
                TestBlocklistUpdateAndFailures();
                TestFourToggleCombinationsAndScope();
                TestCrashRollbackAndEnvironmentSimulations();

                // Faz 2.1 sertlestirme testleri
                TestNativeNrptIsolatedRegistry();
                TestCrashGuardianRealProcessKill();
                TestRealTerminalCliGuardianEndToEnd();
                TestWindows11DohSchemaKeepAliveAndChunked();
                TestRfc5452SpoofedResponseRejection();
                TestDelayed64ConcurrentQueriesAndBudget();

                // Faz 2.2 yasam dongusu ve protokol sertlestirme testleri
                TestPhase22LifecycleAndProtocolHardening();

                // Faz 3.1 Dnscache RPC ve HaGeZi kapsam testleri
                TestPhase31DnscacheRpcProbeAndHaGeZiScope();

                // Faz 4 guvenlik sertlestirmesi ve 5.650+ deterministik fuzzing testleri
                TestPhase4SecurityHardeningAndDeterministicFuzzing();

                // Gercek conhost.exe (CP857 + Raster fonttan TrueType gecisi, WriteConsoleW ve 7x53 ortali ekran tamponu) testi
                TestRealConhostFontWriteConsoleWAnd7x53Buffer();

                Console.WriteLine("\nFaz 2 + 2.1 + 2.2 + 3.1 + 4 C# testleri eksiksiz geçti: " + _passed);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                return 1;
            }
        }
    }
}
