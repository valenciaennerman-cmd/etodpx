using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Etodpx.AdBlock;
using Etodpx.TestSupport;

namespace Etodpx.Bench
{
    // Gelistirici benchmark araci (kullanici terminaline konulmaz).
    // Olcum A (Yerel NXDOMAIN sicak yolu) ve Olcum B (30ms/80ms gecikmeli ust sunucu izinli sorgu yolu)
    // birbirinden tamamen ayri ve seffaf olarak raporlanir.
    internal static class BenchAdBlock
    {
        private static IEnumerable<string> GenerateRules(int count)
        {
            for (int i = 0; i < count; i++)
            {
                yield return "ad-" + i.ToString(CultureInfo.InvariantCulture) +
                             ".pool" + (i & 511).ToString(CultureInfo.InvariantCulture) +
                             ".benchads.net";
            }
        }

        private static byte[] BuildQuery(ushort id, string host)
        {
            using (var ms = new MemoryStream())
            {
                ms.Write(new byte[] { (byte)(id >> 8), (byte)id, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 }, 0, 12);
                foreach (string lbl in host.Split('.'))
                {
                    byte[] b = Encoding.ASCII.GetBytes(lbl);
                    ms.WriteByte((byte)b.Length);
                    ms.Write(b, 0, b.Length);
                }
                ms.Write(new byte[] { 0, 0, 1, 0, 1 }, 0, 5);
                return ms.ToArray();
            }
        }

        private static void MeasureIsolatedProcessIdle(string exePath, string listDir, string label)
        {
            string tempExe = Path.Combine(listDir, "etodpx-terminal.exe");
            File.Copy(exePath, tempExe, true);
            string srcConf = Path.Combine(Path.GetDirectoryName(exePath), "etodpx.conf");
            if (File.Exists(srcConf)) File.Copy(srcConf, Path.Combine(listDir, "etodpx.conf"), true);
            string srcHosts = Path.Combine(Path.GetDirectoryName(exePath), "hosts.txt");
            if (File.Exists(srcHosts)) File.Copy(srcHosts, Path.Combine(listDir, "hosts.txt"), true);

            var psi = new ProcessStartInfo(tempExe, "--izole")
            {
                WorkingDirectory = listDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using (Process p = Process.Start(psi))
            {
                p.StandardInput.Write("2");
                p.StandardInput.Flush();

                var sb = new StringBuilder();
                var waitSw = Stopwatch.StartNew();
                while (waitSw.ElapsedMilliseconds < 15000)
                {
                    int ch = p.StandardOutput.Read();
                    if (ch < 0) break;
                    sb.Append((char)ch);
                    if (sb.ToString().Contains("İzole test portu:")) break;
                }

                Thread.Sleep(500);
                p.Refresh();
                TimeSpan cpuStart = p.TotalProcessorTime;
                Thread.Sleep(5000);
                p.Refresh();
                TimeSpan cpuDelta = p.TotalProcessorTime - cpuStart;
                double wsMiB = p.WorkingSet64 / (1024.0 * 1024.0);
                double privMiB = p.PrivateMemorySize64 / (1024.0 * 1024.0);

                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "  [Boşta 5sn | {0,-14}] Çalışma Kümesi: {1,6:F2} MiB | Özel Bellek: {2,6:F2} MiB | CPU Farkı: {3,5:F1} ms",
                    label, wsMiB, privMiB, cpuDelta.TotalMilliseconds));

                p.StandardInput.WriteLine("q");
                p.StandardInput.Close();
                if (!p.WaitForExit(5000)) { try { p.Kill(); } catch { } }
            }
        }

        // OLCUM A: Yalnizca gercekten engellenen (NXDOMAIN RCODE=3) sorgularin yerel sicak yol kapasitesi.
        private static void MeasureLocalBlockedPath(int ruleCount)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long memBefore = GC.GetTotalMemory(true);

            var swLoad = Stopwatch.StartNew();
            var rules = new DomainRules(GenerateRules(ruleCount));
            swLoad.Stop();

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long memAfter = GC.GetTotalMemory(true);
            double heapMiB = Math.Max(0, memAfter - memBefore) / (1024.0 * 1024.0);

            byte[] hitSample = Encoding.ASCII.GetBytes("cdn.ad-" + (ruleCount / 2) + ".pool" + ((ruleCount / 2) & 511) + ".benchads.net");
            byte[] missSample = Encoding.ASCII.GetBytes("www.clean-domain-benchmark.org");

            for (int w = 0; w < 5000; w++)
            {
                rules.BlocksAsciiLower(hitSample, 0, hitSample.Length);
                rules.BlocksAsciiLower(missSample, 0, missSample.Length);
            }

            int lookupOps = 200000;
            var swLookup = Stopwatch.StartNew();
            int hits = 0;
            for (int i = 0; i < lookupOps / 2; i++)
            {
                if (rules.BlocksAsciiLower(hitSample, 0, hitSample.Length)) hits++;
                if (rules.BlocksAsciiLower(missSample, 0, missSample.Length)) hits++;
            }
            swLookup.Stop();
            double nsPerLookup = (swLookup.Elapsed.TotalMilliseconds * 1000000.0) / lookupOps;

            using (var sink = new DnsSink(rules, IPAddress.Loopback, 0))
            {
                var ep = new IPEndPoint(IPAddress.Loopback, sink.Port);
                byte[] pktBlocked1 = BuildQuery(0x1111, "sub.ad-" + (ruleCount - 1) + ".pool" + ((ruleCount - 1) & 511) + ".benchads.net");
                byte[] pktBlocked2 = BuildQuery(0x2222, "img.ad-0.pool0.benchads.net");

                int latSamples = 2000;
                double[] latenciesMs = new double[latSamples];
                using (var udp = new UdpClient(AddressFamily.InterNetwork))
                {
                    udp.Client.ReceiveTimeout = 2000;
                    udp.Connect(ep);
                    IPEndPoint from = ep;
                    for (int w = 0; w < 100; w++)
                    {
                        udp.Send(pktBlocked1, pktBlocked1.Length);
                        byte[] warmRep = udp.Receive(ref from);
                        if ((warmRep[3] & 0x0F) != 3) throw new Exception("Beklenmeyen RCODE (NXDOMAIN bekleniyordu).");
                    }

                    for (int i = 0; i < latSamples; i++)
                    {
                        byte[] q = (i & 1) == 0 ? pktBlocked1 : pktBlocked2;
                        long t0 = Stopwatch.GetTimestamp();
                        udp.Send(q, q.Length);
                        byte[] rep = udp.Receive(ref from);
                        long t1 = Stopwatch.GetTimestamp();
                        if ((rep[3] & 0x0F) != 3) throw new Exception("NXDOMAIN doğrulaması başarısız.");
                        latenciesMs[i] = (t1 - t0) * 1000.0 / Stopwatch.Frequency;
                    }
                }
                Array.Sort(latenciesMs);
                double p50 = latenciesMs[(int)(latSamples * 0.50)];
                double p95 = latenciesMs[(int)(latSamples * 0.95)];
                double p99 = latenciesMs[(int)(latSamples * 0.99)];
                double sum = 0;
                for (int i = 0; i < latSamples; i++) sum += latenciesMs[i];
                double avg = sum / latSamples;

                Process self = Process.GetCurrentProcess();
                self.Refresh();
                TimeSpan cpu0 = self.TotalProcessorTime;
                int threads = 16;
                int perThread = 2500;
                int totalQueries = threads * perThread;
                int rem = threads;
                int badReplies = 0;
                var done = new ManualResetEvent(false);

                var swQps = Stopwatch.StartNew();
                for (int t = 0; t < threads; t++)
                {
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        try
                        {
                            using (var u = new UdpClient(AddressFamily.InterNetwork))
                            {
                                u.Client.ReceiveTimeout = 3000;
                                u.Connect(ep);
                                IPEndPoint from = ep;
                                byte[] b1 = (byte[])pktBlocked1.Clone();
                                byte[] b2 = (byte[])pktBlocked2.Clone();
                                for (int k = 0; k < perThread; k++)
                                {
                                    byte[] p = (k & 1) == 0 ? b1 : b2;
                                    u.Send(p, p.Length);
                                    byte[] r = u.Receive(ref from);
                                    if ((r[3] & 0x0F) != 3) Interlocked.Increment(ref badReplies);
                                }
                            }
                        }
                        finally
                        {
                            if (Interlocked.Decrement(ref rem) == 0) done.Set();
                        }
                    });
                }
                done.WaitOne(30000);
                swQps.Stop();
                if (badReplies != 0) throw new Exception("Yük altında hatalı NXDOMAIN yanıtı: " + badReplies);

                self.Refresh();
                TimeSpan cpuUsed = self.TotalProcessorTime - cpu0;
                double qps = totalQueries / swQps.Elapsed.TotalSeconds;
                double cpuPct = (cpuUsed.TotalMilliseconds / (swQps.Elapsed.TotalMilliseconds * Environment.ProcessorCount)) * 100.0;
                double loadWsMiB = self.WorkingSet64 / (1024.0 * 1024.0);

                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "\n  === Ölçek: {0:N0} Kural (%100 Gerçek NXDOMAIN Engelleme) ===", ruleCount));
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "  Yükleme Süresi       : {0:F1} ms | Kural Tablosu Yönetilen Bellek: {1:F2} MiB",
                    swLoad.Elapsed.TotalMilliseconds, heapMiB));
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "  Bellek İçi Eşleşme   : {0:F0} ns/sorgu ({1:N0} eşleşme/sn, doğrulama={2})",
                    nsPerLookup, 1000000000.0 / nsPerLookup, hits));
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "  NXDOMAIN Gecikmesi   : ort={0:F3} ms | p50={1:F3} ms | p95={2:F3} ms | p99={3:F3} ms",
                    avg, p50, p95, p99));
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "  NXDOMAIN Kapasitesi  : {0:N0} QPS (16 iş parçacığı, {1:N0} sorgu) | CPU: %{2:F1} | Çalışma Kümesi: {3:F2} MiB",
                    qps, totalQueries, cpuPct, loadWsMiB));
            }
        }

        // OLCUM B: 100.000 aktif kural varken 30 ms ve 80 ms gecikmeli UDP ve Keep-Alive DoH ust sunucularina
        // karsi 64 eszamanli izinli sorgu gecikmesi, toplam duvar saati suresi ve TLS el sikisma yeniden kullanim orani.
        private static void MeasureAllowedForwardedPath()
        {
            var rules = new DomainRules(GenerateRules(100000));

            foreach (int delayMs in new[] { 30, 80 })
            {
                // 1) Gecikmeli UDP Ust Sunucu (64 eszamanli istemci x 3 dalga = 192 izinli sorgu)
                using (var udpServer = new AsyncDelayedUdpDnsServer(IPAddress.Loopback, delayMs))
                {
                    var bridge = new DelayedUdpUpstreamAdapter(udpServer.EndPoint);
                    using (var sink = new DnsSink(rules, IPAddress.Loopback, 0, bridge))
                    {
                        RunAllowedWaveBenchmark(
                            "UDP Üst Sunucu (" + delayMs + " ms RTT)",
                            new IPEndPoint(IPAddress.Loopback, sink.Port),
                            64,
                            3,
                            null);
                    }
                }

                // 2) Gecikmeli TLS 1.2 Keep-Alive DoH Ust Sunucu (64 eszamanli istemci x 3 dalga = 192 izinli sorgu)
                using (var dohServer = new LocalTlsDohServer("localhost", delayMs))
                using (SystemDnsUpstream dohUpstream = SystemDnsUpstream.CreateCustomDohForTesting(
                    dohServer.EndPoint, "localhost", "/dns-query", dohServer.ValidateServerCert))
                using (var sink = new DnsSink(rules, IPAddress.Loopback, 0, dohUpstream))
                {
                    var sinkEp = new IPEndPoint(IPAddress.Loopback, sink.Port);
                    // Havuzu isitmak icin 4 ön sorgu, ardindan 64 eszamanli x 3 dalga (toplam 196 sorgu)
                    for (int w = 0; w < 4; w++)
                    {
                        using (var u = new UdpClient(AddressFamily.InterNetwork))
                        {
                            u.Client.ReceiveTimeout = 3000;
                            u.Connect(sinkEp);
                            byte[] q = BuildQuery((ushort)(0x0100 + w), "warm-" + w + ".discord.com");
                            u.Send(q, q.Length);
                            IPEndPoint from = sinkEp;
                            u.Receive(ref from);
                        }
                    }

                    RunAllowedWaveBenchmark(
                        "Keep-Alive DoH (" + delayMs + " ms RTT)",
                        sinkEp,
                        64,
                        3,
                        dohServer);
                }
            }
        }

        private sealed class DelayedUdpUpstreamAdapter : IDnsUpstream
        {
            private readonly IPEndPoint _ep;
            public DelayedUdpUpstreamAdapter(IPEndPoint ep) { _ep = ep; }

            public int Forward(byte[] query, int queryLength, bool preferTcp, byte[] responseBuffer)
            {
                return SystemDnsUpstream.ForwardToEndPoint(_ep, query, queryLength, preferTcp, responseBuffer);
            }

            public Task<int> ForwardAsync(byte[] query, int queryLength, bool preferTcp, byte[] responseBuffer, CancellationToken ct)
            {
                return SystemDnsUpstream.ForwardToEndPointAsync(_ep, query, queryLength, preferTcp, responseBuffer, ct);
            }

            public string[] GetFailoverServers() { return new string[0]; }
            public void Refresh() { }
        }

        private static void RunAllowedWaveBenchmark(
            string label, IPEndPoint sinkEp, int concurrency, int waves, LocalTlsDohServer dohServer)
        {
            int totalQueries = concurrency * waves;
            double[] samples = new double[totalQueries];
            int failures = 0;

            var swTotal = Stopwatch.StartNew();
            for (int w = 0; w < waves; w++)
            {
                Task[] tasks = new Task[concurrency];
                for (int c = 0; c < concurrency; c++)
                {
                    int sampleIdx = w * concurrency + c;
                    tasks[c] = Task.Run(async delegate
                    {
                        ushort tx = (ushort)(0xA000 + sampleIdx);
                        byte[] q = BuildQuery(tx, "allowed-" + sampleIdx + ".discord.com");
                        using (var udp = new UdpClient(AddressFamily.InterNetwork))
                        {
                            long t0 = Stopwatch.GetTimestamp();
                            udp.Connect(sinkEp);
                            await udp.SendAsync(q, q.Length).ConfigureAwait(false);
                            UdpReceiveResult res = await udp.ReceiveAsync().ConfigureAwait(false);
                            long t1 = Stopwatch.GetTimestamp();

                            byte[] buf = res.Buffer;
                            if (buf == null || buf.Length < 20 || (buf[3] & 0x0F) != 0)
                                Interlocked.Increment(ref failures);

                            samples[sampleIdx] = (t1 - t0) * 1000.0 / Stopwatch.Frequency;
                        }
                    });
                }
                Task.WaitAll(tasks, 15000);
            }
            swTotal.Stop();

            if (failures != 0)
                throw new Exception(label + " sırasında başarısız izinli sorgu sayısı: " + failures);

            Array.Sort(samples);
            double p50 = samples[(int)(totalQueries * 0.50)];
            double p95 = samples[(int)(totalQueries * 0.95)];
            double p99 = samples[(int)(totalQueries * 0.99)];
            double sum = 0;
            for (int i = 0; i < totalQueries; i++) sum += samples[i];
            double avg = sum / totalQueries;
            double effQps = totalQueries / swTotal.Elapsed.TotalSeconds;

            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "\n  --- {0} | 64 Eşzamanlı x {1} Dalga = {2} İzinli Sorgu ---",
                label, waves, totalQueries));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "  Toplam Duvar Süresi  : {0:F1} ms | Etkin İzinli Kapasite: {1:N0} QPS",
                swTotal.Elapsed.TotalMilliseconds, effQps));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "  İzinli Sorgu Gecikme : ort={0:F2} ms | p50={1:F2} ms | p95={2:F2} ms | p99={3:F2} ms",
                avg, p50, p95, p99));

            if (dohServer != null)
            {
                int reqs = dohServer.HttpRequests;
                int handshakes = dohServer.TlsHandshakes;
                double reusePct = reqs > 0 ? ((double)(reqs - handshakes) / reqs) * 100.0 : 0.0;
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "  TLS Bağlantı Havuzu  : {0} DoH sorgusunda {1} TLS el sıkışması (Yeniden Kullanım: %{2:F1})",
                    reqs, handshakes, reusePct));
            }
        }

        private static int Main()
        {
            Console.OutputEncoding = Encoding.UTF8;
            Console.WriteLine("EtoDPX Next — Faz 2.1 Ayrıştırılmış Geliştirici Benchmark Paketi");
            Console.WriteLine("================================================================");

            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string terminalExe = Path.Combine(baseDir, "etodpx-terminal.exe");

            Console.WriteLine("\n1) İzole Terminal Boşta Çalışma Kümesi ve CPU (Faz 0 ile Aynı Koşul: 5 sn Boşta)");
            foreach (int count in new[] { 24, 100000, 500000 })
            {
                string tmp = Path.Combine(Path.GetTempPath(), "etodpx-bench-" + count + "-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tmp);
                try
                {
                    if (count == 24)
                    {
                        string rootStarter = Path.GetFullPath(Path.Combine(baseDir, @"..\adblock.txt"));
                        if (File.Exists(rootStarter))
                            File.Copy(rootStarter, Path.Combine(tmp, "adblock.txt"), true);
                        else
                            File.WriteAllLines(Path.Combine(tmp, "adblock.txt"), GenerateRules(24), new UTF8Encoding(false));
                    }
                    else
                        File.WriteAllLines(Path.Combine(tmp, "adblock.txt"), GenerateRules(count), new UTF8Encoding(false));

                    MeasureIsolatedProcessIdle(terminalExe, tmp, count.ToString("N0", CultureInfo.InvariantCulture) + " kural");
                }
                finally
                {
                    try { Directory.Delete(tmp, true); } catch { }
                }
            }

            Console.WriteLine("\n2) ÖLÇÜM A — Yerel Engelleme Sıcak Yolu (%100 NXDOMAIN Yanıtları)");
            foreach (int scale in new[] { 24, 100000, 242633, 500000 })
            {
                MeasureLocalBlockedPath(scale);
            }

            Console.WriteLine("\n3) ÖLÇÜM B — Gecikmeli Üst Sunucu İzinli Sorgu Yolu (100.000 Aktif Kural + 64 Eşzamanlı İzinli Sorgu)");
            MeasureAllowedForwardedPath();

            return 0;
        }
    }
}
