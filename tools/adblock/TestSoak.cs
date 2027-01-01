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

namespace Etodpx.Test
{
    internal static class TestSoak
    {
        private sealed class IsolatedSoakPolicy : IDnsReliabilityPolicy
        {
            public int ApplyCount;
            public int RestoreCount;

            public void Apply(DomainRules rules)
            {
                Interlocked.Increment(ref ApplyCount);
            }

            public void ApplyCatchAll(string[] failoverServers, DomainRules rulesForLegacyFallback)
            {
                Interlocked.Increment(ref ApplyCount);
            }

            public void Restore()
            {
                Interlocked.Increment(ref RestoreCount);
            }

            public DnsPolicyHealth CheckHealth()
            {
                return DnsPolicyHealth.Healthy;
            }
        }

        private sealed class SoakSample
        {
            public int Minute;
            public double ElapsedSec;
            public long ValidBlocked;
            public long ValidAllowed;
            public long FuzzSent;
            public long Errors;
            public int HotReloads;
            public int Restarts;
            public int TlsHandshakes;
            public double WorkingSetMiB;
            public double PrivateMiB;
            public double ManagedLiveMiB;
            public int Handles;
            public int Threads;
            public double BlockedP50Ms;
            public double BlockedP95Ms;
            public double BlockedP99Ms;
            public double AllowedP50Ms;
            public double AllowedP95Ms;
            public double AllowedP99Ms;
            public double AllP50Ms;
            public double AllP95Ms;
            public double AllP99Ms;
        }

        private const int TargetMinRules = 242633;
        private const int BurstConcurrency = 56;

        private static long _validBlocked;
        private static long _validAllowed;
        private static long _fuzzSent;
        private static long _errors;
        private static string _firstErrorDetail;

        private static readonly object _latLock = new object();
        private static readonly List<double> _winBlockedMs = new List<double>(32768);
        private static readonly List<double> _winAllowedMs = new List<double>(16384);
        private static readonly List<double> _winAllMs = new List<double>(49152);

        private static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);

            int durationMinutes = 13;
            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if ((args[i] == "--dakika" || args[i] == "--minutes") && i + 1 < args.Length)
                    {
                        int parsed;
                        if (int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) &&
                            parsed >= 1 && parsed <= 240)
                        {
                            durationMinutes = parsed;
                        }
                    }
                }
            }

            try
            {
                return RunSoak(durationMinutes);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("SOAK TESTİ BAŞARISIZ: " + ex);
                return 1;
            }
        }

        private static int RunSoak(int durationMinutes)
        {
            // Test kosucusu ayni surecte hem DnsSink hem LocalTlsDohServer (eszamanli RSA-2048 TLS el sikismalari)
            // calistirdigi icin CLR ThreadPool yokus-tirmanma (hill-climbing) etkisinin Dk 7-8 civarinda yapay
            // thread/handle basamagi olusturmasini onlemek amaciyla on-isinma tabanini baslangicta sabitle.
            int minWorker, minIo;
            ThreadPool.GetMinThreads(out minWorker, out minIo);
            ThreadPool.SetMinThreads(Math.Max(minWorker, 64), Math.Max(minIo, 64));

            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string workDir = Path.Combine(Path.GetTempPath(), "etodpx-soak-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workDir);

            try
            {
                Console.WriteLine("====================================================================================");
                Console.WriteLine("EtoDPX Next — Faz 4 İzole Uzun Süreli Dayanıklılık ve Sızıntı Testi (Soak Test)");
                Console.WriteLine("====================================================================================");

                string blockPath = Path.Combine(workDir, "adblock.txt");
                string allowPath = Path.Combine(workDir, "allowlist.txt");
                PrepareProScaleRuleFiles(baseDir, blockPath, allowPath);

                var loadSw = Stopwatch.StartNew();
                DomainRules initialRules = DomainRules.Load(blockPath, allowPath);
                loadSw.Stop();

                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "Hedef Süre     : {0} dakika ({1} sn) | Eşzamanlı İstemci Patlaması: {2}",
                    durationMinutes, durationMinutes * 60, BurstConcurrency));
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "Yüklenen Liste : {0} engelleme + {1} izin kuralı ({2:F1} ms)",
                    initialRules.BlockCount, initialRules.AllowCount, loadSw.Elapsed.TotalMilliseconds));
                Console.WriteLine();

                var policy = new IsolatedSoakPolicy();
                var samples = new List<SoakSample>(durationMinutes + 2);
                int hotReloads = 0;
                int restarts = 0;

                using (var clientCrew = new DedicatedClientCrew(BurstConcurrency))
                using (var dohServer = new LocalTlsDohServer("doh.soak.etodpx.test", 2))
                using (SystemDnsUpstream dohUpstream = SystemDnsUpstream.CreateCustomDohForTesting(
                    dohServer.EndPoint, "doh.soak.etodpx.test", "/dns-query", dohServer.ValidateServerCert))
                using (var blocker = new AdBlocker(policy, 0, dohUpstream, workDir, false, null))
                {
                    blocker.Start(initialRules);

                    // On-isinma dalgasi: baslangic olcumunden once ThreadPool, Schannel TLS havuzu ve JIT kararli hale gelsin
                    dohServer.DelayMs = 15;
                    clientCrew.RunBurst(new IPEndPoint(IPAddress.Loopback, blocker.Port), 1, 6);
                    dohServer.DropActiveConnections();
                    Thread.Sleep(40);
                    clientCrew.RunBurst(new IPEndPoint(IPAddress.Loopback, blocker.Port), 2, 6);
                    dohServer.DelayMs = 2;
                    MeasureSettledManagedHeapMiB();

                    Interlocked.Exchange(ref _validBlocked, 0);
                    Interlocked.Exchange(ref _validAllowed, 0);
                    Interlocked.Exchange(ref _fuzzSent, 0);
                    Interlocked.Exchange(ref _errors, 0);
                    _firstErrorDetail = null;
                    lock (_latLock)
                    {
                        _winBlockedMs.Clear();
                        _winAllowedMs.Clear();
                        _winAllMs.Clear();
                    }

                    PrintTableHeader();
                    samples.Add(CaptureSample(0, 0.0, hotReloads, restarts, dohServer.TlsHandshakes));
                    PrintSampleRow(samples[0]);

                    double settledWarmupManagedMiB = -1.0;
                    int warmupMinuteIndex = Math.Min(2, durationMinutes);

                    var totalSw = Stopwatch.StartNew();
                    int waveIndex = 0;

                    for (int minute = 1; minute <= durationMinutes; minute++)
                    {
                        double minuteDeadlineSec = minute * 60.0;

                        while (totalSw.Elapsed.TotalSeconds < minuteDeadlineSec)
                        {
                            double remainingInMinute = minuteDeadlineSec - totalSw.Elapsed.TotalSeconds;
                            if (remainingInMinute <= 0.25)
                                break;

                            waveIndex++;
                            int currentPort = blocker.Port;
                            var sinkEp = new IPEndPoint(IPAddress.Loopback, currentPort);

                            // Dalga gecikme ve HTTP aktarım profili (hizli / gecikmeli / chunked / Content-Length)
                            dohServer.DelayMs = (waveIndex % 3 == 0) ? 18 : 2;
                            dohServer.UseChunkedEncoding = (waveIndex % 4 == 0);

                            // 1) Yogun eszamanli sorgu patlamasi (56 paralel istemci, UDP + TCP, A/AAAA/HTTPS + bozuk paket)
                            int perWorkerQueries = (remainingInMinute > 6.0) ? 14 : 6;
                            clientCrew.RunBurst(sinkEp, waveIndex, perWorkerQueries);

                            // 2) Her 4 dalgada bir sessiz bekleme araligi + sunucu tarafi Keep-Alive koparma + ani patlama
                            remainingInMinute = minuteDeadlineSec - totalSw.Elapsed.TotalSeconds;
                            if ((waveIndex % 4 == 0) && remainingInMinute > 4.8)
                            {
                                Thread.Sleep(3200);
                                dohServer.DropActiveConnections();
                                Thread.Sleep(80);
                                clientCrew.RunBurst(sinkEp, waveIndex + 100000, 6);
                            }
                            else if (remainingInMinute > 0.6)
                            {
                                Thread.Sleep(180);
                            }

                            // 3) Canli kural yeniden yukleme (242k+ kural hot-swap, trafik akarken)
                            if (waveIndex % 18 == 0 && (minuteDeadlineSec - totalSw.Elapsed.TotalSeconds) > 2.5)
                            {
                                DomainRules freshRules = DomainRules.Load(blockPath, allowPath);
                                blocker.ReloadRules(freshRules);
                                hotReloads++;
                            }

                            // 4) Periyodik temiz Durdur / Baslat yasam dongusu (port/soket/handle sizintisi kontrolu)
                            if (waveIndex % 35 == 0 && (minuteDeadlineSec - totalSw.Elapsed.TotalSeconds) > 2.5)
                            {
                                blocker.Stop();
                                DomainRules restartRules = DomainRules.Load(blockPath, allowPath);
                                blocker.Start(restartRules);
                                restarts++;
                            }
                        }

                        double waitMs = (minuteDeadlineSec - totalSw.Elapsed.TotalSeconds) * 1000.0;
                        if (waitMs > 5.0)
                        {
                            Thread.Sleep((int)waitMs);
                        }

                        SoakSample snap = CaptureSample(
                            minute, totalSw.Elapsed.TotalSeconds, hotReloads, restarts, dohServer.TlsHandshakes);
                        samples.Add(snap);
                        PrintSampleRow(snap);

                        if (minute == warmupMinuteIndex)
                        {
                            settledWarmupManagedMiB = MeasureSettledManagedHeapMiB();
                        }
                    }

                    double settledFinalManagedMiB = MeasureSettledManagedHeapMiB();
                    if (settledWarmupManagedMiB < 0.0)
                        settledWarmupManagedMiB = settledFinalManagedMiB;

                    blocker.Stop();
                    dohUpstream.Refresh();

                    Console.WriteLine("------------------------------------------------------------------------------------");
                    VerifyNoLeaksAndPrintSummary(
                        samples, warmupMinuteIndex, settledWarmupManagedMiB, settledFinalManagedMiB, baseDir);
                }

                return 0;
            }
            finally
            {
                try { Directory.Delete(workDir, true); } catch { }
            }
        }

        private static void PrepareProScaleRuleFiles(string baseDir, string dstBlockPath, string dstAllowPath)
        {
            File.WriteAllText(dstAllowPath,
                "# Soak izin listesi\r\n" +
                "allow.soak-ad-0.blocktest.net\r\n" +
                "allow.static.doubleclick.net\r\n",
                new UTF8Encoding(false));

            string binBlockPath = Path.Combine(baseDir, "adblock.txt");
            var sb = new StringBuilder(6 * 1024 * 1024);
            int existingLines = 0;

            if (File.Exists(binBlockPath))
            {
                foreach (string line in File.ReadLines(binBlockPath, Encoding.UTF8))
                {
                    sb.AppendLine(line);
                    string trimmed = line.Trim();
                    if (trimmed.Length > 0 && trimmed[0] != '#' && trimmed[0] != '!' && trimmed[0] != ';')
                        existingLines++;
                }
            }

            // Her kosulda bilinen test alan adlarini ve en az HaGeZi Multi PRO (242.633+) olcegini garanti et.
            sb.AppendLine("static.doubleclick.net");
            sb.AppendLine("pagead2.googlesyndication.com");
            sb.AppendLine("_telemetry.soak.blocktest.net");

            int idx = 0;
            while (existingLines < TargetMinRules + 500)
            {
                sb.Append("soak-ad-")
                  .Append(idx.ToString(CultureInfo.InvariantCulture))
                  .Append(".shard")
                  .Append((idx & 255).ToString(CultureInfo.InvariantCulture))
                  .AppendLine(".blocktest.net");
                idx++;
                existingLines++;
            }

            for (int k = 0; k < 200; k++)
            {
                sb.Append("soak-ad-")
                  .Append(k.ToString(CultureInfo.InvariantCulture))
                  .AppendLine(".blocktest.net");
            }

            File.WriteAllText(dstBlockPath, sb.ToString(), new UTF8Encoding(false));
        }

        // Uretimde harici istemci surecleri (tarayici / Dnscache) EtoDPX'in kendi .NET ThreadPool'unu tuketmez.
        // Ayni surec icindeki soak testinde senkron istemci soketlerinin DnsSink ThreadPool'unu bogmamasi icin
        // istemci yuku sabit harici is parcacigi havuzundan (dedicated OS threads) gonderilir.
        private sealed class DedicatedClientCrew : IDisposable
        {
            private readonly Thread[] _threads;
            private readonly ManualResetEventSlim _startGate = new ManualResetEventSlim(false);
            private readonly ManualResetEventSlim _doneGate = new ManualResetEventSlim(true);
            private volatile bool _disposed;
            private IPEndPoint _targetEp;
            private int _waveSeed;
            private int _queriesPerWorker;
            private int _remainingWorkers;
            private int _generation;

            public DedicatedClientCrew(int workerCount)
            {
                _threads = new Thread[workerCount];
                for (int i = 0; i < workerCount; i++)
                {
                    int workerId = i;
                    var t = new Thread(delegate() { WorkerLoop(workerId); });
                    t.IsBackground = true;
                    t.Name = "SoakClient-" + workerId.ToString(CultureInfo.InvariantCulture);
                    t.Start();
                    _threads[i] = t;
                }
            }

            public void RunBurst(IPEndPoint sinkEp, int waveSeed, int queriesPerWorker)
            {
                _targetEp = sinkEp;
                _waveSeed = waveSeed;
                _queriesPerWorker = queriesPerWorker;
                _remainingWorkers = _threads.Length;
                _doneGate.Reset();
                Interlocked.Increment(ref _generation);
                _startGate.Set();
                _doneGate.Wait();
                _startGate.Reset();
            }

            private void WorkerLoop(int workerId)
            {
                int seenGen = 0;
                using (var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                {
                    udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                    udp.ReceiveTimeout = 2500;
                    udp.SendTimeout = 2500;

                    while (!_disposed)
                    {
                        _startGate.Wait();
                        if (_disposed) return;

                        int curGen = Volatile.Read(ref _generation);
                        if (curGen == seenGen)
                        {
                            Thread.Yield();
                            continue;
                        }
                        seenGen = curGen;

                        try
                        {
                            ExecuteWorkerWave(udp, _targetEp, _waveSeed, workerId, _queriesPerWorker);
                        }
                        finally
                        {
                            if (Interlocked.Decrement(ref _remainingWorkers) == 0)
                            {
                                _doneGate.Set();
                            }
                        }
                    }
                }
            }

            public void Dispose()
            {
                _disposed = true;
                _startGate.Set();
                for (int i = 0; i < _threads.Length; i++)
                {
                    try { _threads[i].Join(1000); } catch { }
                }
                _startGate.Dispose();
                _doneGate.Dispose();
            }
        }

        private static void ExecuteWorkerWave(Socket udp, IPEndPoint sinkEp, int waveSeed, int workerId, int count)
        {
            var rng = new Random(unchecked(waveSeed * 7919 + workerId * 104729 + 0x50A4));
            byte[] recvBuf = new byte[4096];

            for (int i = 0; i < count; i++)
                {
                    int mix = (workerId + i + waveSeed) % 12;

                    // %8 oraninda kasitli bozuk fuzz paketi enjekte et (sunucu kararliligini yuk altinda sinamak icin)
                    if (mix == 11)
                    {
                        byte[] bad = BuildMalformedSoakPacket(rng, workerId + i);
                        try { udp.SendTo(bad, 0, bad.Length, SocketFlags.None, sinkEp); }
                        catch { }
                        Interlocked.Increment(ref _fuzzSent);
                        continue;
                    }

                    bool expectBlocked;
                    string qname;
                    ushort qtype;

                    if (mix <= 6)
                    {
                        // Engellenen sorgular (A, AAAA, HTTPS Type 65)
                        expectBlocked = true;
                        int pick = (workerId * 17 + i) % 4;
                        if (pick == 0) qname = "static.doubleclick.net";
                        else if (pick == 1) qname = "sub.pagead2.googlesyndication.com";
                        else if (pick == 2) qname = "_telemetry.soak.blocktest.net";
                        else qname = "tracker.soak-ad-" + ((workerId + i) % 150).ToString(CultureInfo.InvariantCulture) + ".blocktest.net";

                        qtype = (mix == 2) ? (ushort)28 : ((mix == 5) ? (ushort)65 : (ushort)1);
                    }
                    else
                    {
                        // Izinli sorgular (Keep-Alive DoH ust sunucuya iletilir: A, AAAA, HTTPS Type 65 + allowlist)
                        expectBlocked = false;
                        if (mix == 7)
                        {
                            qname = "allow.soak-ad-0.blocktest.net";
                            qtype = 1;
                        }
                        else if (mix == 8)
                        {
                            qname = "ipv6.clean-" + (workerId % 32).ToString(CultureInfo.InvariantCulture) + ".example.org";
                            qtype = 28;
                        }
                        else if (mix == 9)
                        {
                            qname = "https-rr.clean-" + (i % 32).ToString(CultureInfo.InvariantCulture) + ".example.com";
                            qtype = 65;
                        }
                        else
                        {
                            qname = "api-" + ((workerId + i) % 64).ToString(CultureInfo.InvariantCulture) + ".example.net";
                            qtype = 1;
                        }
                    }

                    ushort txId = (ushort)rng.Next(1, 65535);
                    byte[] query = BuildDnsQuery(txId, qname, qtype);
                    bool useTcp = (mix == 6 || (mix == 10 && (i % 3 == 0)));

                    long t0 = Stopwatch.GetTimestamp();
                    int respLen = 0;
                    int rcode = -1;

                    try
                    {
                        if (!useTcp)
                        {
                            udp.SendTo(query, 0, query.Length, SocketFlags.None, sinkEp);
                            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                            respLen = udp.ReceiveFrom(recvBuf, 0, recvBuf.Length, SocketFlags.None, ref from);
                            while (respLen >= 12 && ((recvBuf[0] << 8) | recvBuf[1]) != txId)
                            {
                                respLen = udp.ReceiveFrom(recvBuf, 0, recvBuf.Length, SocketFlags.None, ref from);
                            }
                            if (respLen >= 12)
                                rcode = recvBuf[3] & 0x0F;
                        }
                        else
                        {
                            using (var tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
                            {
                                tcp.NoDelay = true;
                                tcp.ReceiveTimeout = 2500;
                                tcp.SendTimeout = 2500;
                                tcp.Connect(sinkEp);
                                byte[] frame = new byte[2 + query.Length];
                                frame[0] = (byte)(query.Length >> 8);
                                frame[1] = (byte)query.Length;
                                Buffer.BlockCopy(query, 0, frame, 2, query.Length);
                                tcp.Send(frame);

                                if (ReadSocketExact(tcp, recvBuf, 2))
                                {
                                    int len = (recvBuf[0] << 8) | recvBuf[1];
                                    if (len >= 12 && len <= recvBuf.Length && ReadSocketExact(tcp, recvBuf, len))
                                    {
                                        respLen = len;
                                        if (((recvBuf[0] << 8) | recvBuf[1]) == txId)
                                            rcode = recvBuf[3] & 0x0F;
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        RecordError("İstisna (" + qname + ", tcp=" + useTcp + "): " + ex.Message);
                        continue;
                    }

                    double elapsedMs = ((Stopwatch.GetTimestamp() - t0) * 1000.0) / Stopwatch.Frequency;
                    int expectedRcode = expectBlocked ? 3 : 0;

                    if (respLen < 12 || rcode != expectedRcode)
                    {
                        RecordError("Yanlış RCODE (" + qname + ", beklenen=" + expectedRcode + ", gelen=" + rcode + ", tcp=" + useTcp + ")");
                        continue;
                    }

                    if (expectBlocked)
                        Interlocked.Increment(ref _validBlocked);
                    else
                        Interlocked.Increment(ref _validAllowed);

                    lock (_latLock)
                    {
                        _winAllMs.Add(elapsedMs);
                        if (expectBlocked) _winBlockedMs.Add(elapsedMs);
                        else _winAllowedMs.Add(elapsedMs);
                    }
                }
        }

        private static bool ReadSocketExact(Socket s, byte[] buf, int count)
        {
            int pos = 0;
            while (pos < count)
            {
                int r = s.Receive(buf, pos, count - pos, SocketFlags.None);
                if (r <= 0) return false;
                pos += r;
            }
            return true;
        }

        private static void RecordError(string detail)
        {
            Interlocked.Increment(ref _errors);
            Interlocked.CompareExchange(ref _firstErrorDetail, detail, null);
        }

        private static byte[] BuildDnsQuery(ushort txId, string domain, ushort qtype)
        {
            using (var ms = new MemoryStream(64))
            {
                ms.WriteByte((byte)(txId >> 8));
                ms.WriteByte((byte)txId);
                ms.WriteByte(0x01);
                ms.WriteByte(0x00);
                ms.WriteByte(0x00);
                ms.WriteByte(0x01);
                ms.WriteByte(0x00); ms.WriteByte(0x00);
                ms.WriteByte(0x00); ms.WriteByte(0x00);
                ms.WriteByte(0x00); ms.WriteByte(0x00);

                string[] parts = domain.Split('.');
                for (int i = 0; i < parts.Length; i++)
                {
                    byte[] lb = Encoding.ASCII.GetBytes(parts[i]);
                    ms.WriteByte((byte)lb.Length);
                    ms.Write(lb, 0, lb.Length);
                }
                ms.WriteByte(0x00);
                ms.WriteByte((byte)(qtype >> 8));
                ms.WriteByte((byte)qtype);
                ms.WriteByte(0x00);
                ms.WriteByte(0x01);
                return ms.ToArray();
            }
        }

        private static byte[] BuildMalformedSoakPacket(Random rng, int step)
        {
            int kind = step % 4;
            if (kind == 0)
            {
                return new byte[] { 0xDE, 0xAD, 0x01, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0, 0xC0, 0x0C, 0, 1, 0, 1 };
            }
            if (kind == 1)
            {
                byte[] shortHdr = new byte[rng.Next(1, 12)];
                rng.NextBytes(shortHdr);
                return shortHdr;
            }
            if (kind == 2)
            {
                return new byte[] { 0x11, 0x22, 0x01, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0, 99, 65, 66, 67, 0, 0, 1, 0, 1 };
            }
            byte[] rnd = new byte[rng.Next(18, 300)];
            rng.NextBytes(rnd);
            return rnd;
        }

        private static SoakSample CaptureSample(int minute, double elapsedSec, int hotReloads, int restarts, int handshakes)
        {
            double[] blockedArr;
            double[] allowedArr;
            double[] allArr;

            lock (_latLock)
            {
                blockedArr = _winBlockedMs.ToArray();
                allowedArr = _winAllowedMs.ToArray();
                allArr = _winAllMs.ToArray();
                _winBlockedMs.Clear();
                _winAllowedMs.Clear();
                _winAllMs.Clear();
            }

            Array.Sort(blockedArr);
            Array.Sort(allowedArr);
            Array.Sort(allArr);

            using (Process proc = Process.GetCurrentProcess())
            {
                proc.Refresh();
                return new SoakSample
                {
                    Minute = minute,
                    ElapsedSec = elapsedSec,
                    ValidBlocked = Interlocked.Read(ref _validBlocked),
                    ValidAllowed = Interlocked.Read(ref _validAllowed),
                    FuzzSent = Interlocked.Read(ref _fuzzSent),
                    Errors = Interlocked.Read(ref _errors),
                    HotReloads = hotReloads,
                    Restarts = restarts,
                    TlsHandshakes = Volatile.Read(ref handshakes),
                    WorkingSetMiB = proc.WorkingSet64 / (1024.0 * 1024.0),
                    PrivateMiB = proc.PrivateMemorySize64 / (1024.0 * 1024.0),
                    ManagedLiveMiB = GC.GetTotalMemory(false) / (1024.0 * 1024.0),
                    Handles = proc.HandleCount,
                    Threads = proc.Threads.Count,
                    BlockedP50Ms = Percentile(blockedArr, 0.50),
                    BlockedP95Ms = Percentile(blockedArr, 0.95),
                    BlockedP99Ms = Percentile(blockedArr, 0.99),
                    AllowedP50Ms = Percentile(allowedArr, 0.50),
                    AllowedP95Ms = Percentile(allowedArr, 0.95),
                    AllowedP99Ms = Percentile(allowedArr, 0.99),
                    AllP50Ms = Percentile(allArr, 0.50),
                    AllP95Ms = Percentile(allArr, 0.95),
                    AllP99Ms = Percentile(allArr, 0.99)
                };
            }
        }

        private static double MeasureSettledManagedHeapMiB()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            return GC.GetTotalMemory(true) / (1024.0 * 1024.0);
        }

        private static double Percentile(double[] sorted, double p)
        {
            if (sorted == null || sorted.Length == 0) return 0.0;
            int idx = (int)Math.Ceiling(p * sorted.Length) - 1;
            if (idx < 0) idx = 0;
            if (idx >= sorted.Length) idx = sorted.Length - 1;
            return sorted[idx];
        }

        private static void PrintTableHeader()
        {
            Console.WriteLine("Dk | ToplamSorgu | Hata | WorkSet |  GC-Mem | Handle | Thread | Genel p50/p95/p99 (ms)  | Engel p50/p99 | DoH p50/p99");
            Console.WriteLine("---|-------------|------|---------|---------|--------|--------|-------------------------|---------------|-------------");
        }

        private static void PrintSampleRow(SoakSample s)
        {
            long totalValid = s.ValidBlocked + s.ValidAllowed;
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "{0,2} | {1,11} | {2,4} | {3,6:F1}M | {4,6:F1}M | {5,6} | {6,6} | {7,5:F2} / {8,5:F2} / {9,6:F2} | {10,5:F3}/{11,6:F3} | {12,5:F2}/{13,6:F2}",
                s.Minute,
                totalValid,
                s.Errors,
                s.WorkingSetMiB,
                s.ManagedLiveMiB,
                s.Handles,
                s.Threads,
                s.AllP50Ms, s.AllP95Ms, s.AllP99Ms,
                s.BlockedP50Ms, s.BlockedP99Ms,
                s.AllowedP50Ms, s.AllowedP99Ms));
        }

        private static double ComputeLinearSlopePerMinute(List<SoakSample> samples, int startIdx, Func<SoakSample, double> selector)
        {
            int n = samples.Count - startIdx;
            if (n < 2) return 0.0;

            double sumX = 0, sumY = 0, sumXY = 0, sumXX = 0;
            for (int i = startIdx; i < samples.Count; i++)
            {
                double x = samples[i].Minute;
                double y = selector(samples[i]);
                sumX += x;
                sumY += y;
                sumXY += x * y;
                sumXX += x * x;
            }
            double denom = (n * sumXX) - (sumX * sumX);
            if (Math.Abs(denom) < 1e-9) return 0.0;
            return ((n * sumXY) - (sumX * sumY)) / denom;
        }

        private static void VerifyNoLeaksAndPrintSummary(
            List<SoakSample> samples,
            int warmupIdx,
            double warmupSettledGcMiB,
            double finalSettledGcMiB,
            string binOutDir)
        {
            SoakSample warm = samples[Math.Min(warmupIdx, samples.Count - 1)];
            SoakSample last = samples[samples.Count - 1];

            double settledGcDeltaMiB = finalSettledGcMiB - warmupSettledGcMiB;
            double workingSetDeltaMiB = last.WorkingSetMiB - warm.WorkingSetMiB;
            int handleDelta = last.Handles - warm.Handles;
            int threadDelta = last.Threads - warm.Threads;

            double wsSlope = ComputeLinearSlopePerMinute(samples, Math.Min(warmupIdx, samples.Count - 1), delegate(SoakSample x) { return x.WorkingSetMiB; });
            double handleSlope = ComputeLinearSlopePerMinute(samples, Math.Min(warmupIdx, samples.Count - 1), delegate(SoakSample x) { return x.Handles; });
            double threadSlope = ComputeLinearSlopePerMinute(samples, Math.Min(warmupIdx, samples.Count - 1), delegate(SoakSample x) { return x.Threads; });

            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "Toplam Geçerli Sorgu : {0} (Engellenen={1}, İzinli DoH={2}, Enjekte Fuzz={3})",
                last.ValidBlocked + last.ValidAllowed, last.ValidBlocked, last.ValidAllowed, last.FuzzSent));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "Canlı Operasyonlar   : Hot-Reload={0}, Durdur/Başlat={1}, Toplam TLS El Sıkışması={2}",
                last.HotReloads, last.Restarts, last.TlsHandshakes));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "Isınma Sonrası Fark  (Dk {0} -> Dk {1}):", warm.Minute, last.Minute));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "  * Kalıcı GC Belleği: {0:F2} MiB -> {1:F2} MiB (Fark={2:+0.00;-0.00;0.00} MiB)",
                warmupSettledGcMiB, finalSettledGcMiB, settledGcDeltaMiB));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "  * WorkingSet64     : {0:F2} MiB -> {1:F2} MiB (Fark={2:+0.00;-0.00;0.00} MiB, Eğim={3:+0.00;-0.00;0.00} MiB/dk)",
                warm.WorkingSetMiB, last.WorkingSetMiB, workingSetDeltaMiB, wsSlope));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "  * OS Handle Sayısı : {0} -> {1} (Fark={2:+0;-0;0}, Eğim={3:+0.00;-0.00;0.00} handle/dk)",
                warm.Handles, last.Handles, handleDelta, handleSlope));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "  * Thread Sayısı    : {0} -> {1} (Fark={2:+0;-0;0}, Eğim={3:+0.00;-0.00;0.00} thread/dk)",
                warm.Threads, last.Threads, threadDelta, threadSlope));

            // Makine tarafindan okunabilir son kosu tablosunu bin\soak-latest-results.txt icine kaydet (gitignored).
            try
            {
                string reportOut = Path.Combine(binOutDir, "soak-latest-results.txt");
                var rsb = new StringBuilder();
                rsb.AppendLine("# EtoDPX Next Soak Test Latest Results");
                rsb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "summary|blocked={0}|allowed={1}|fuzz={2}|errors={3}|reloads={4}|restarts={5}|tls={6}|gc_warm={7:F2}|gc_final={8:F2}|ws_slope={9:F3}|handle_slope={10:F3}|thread_slope={11:F3}",
                    last.ValidBlocked, last.ValidAllowed, last.FuzzSent, last.Errors,
                    last.HotReloads, last.Restarts, last.TlsHandshakes,
                    warmupSettledGcMiB, finalSettledGcMiB, wsSlope, handleSlope, threadSlope));
                for (int i = 0; i < samples.Count; i++)
                {
                    SoakSample s = samples[i];
                    rsb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "row|min={0}|queries={1}|errors={2}|ws={3:F2}|priv={4:F2}|gc={5:F2}|handles={6}|threads={7}|p50={8:F3}|p95={9:F3}|p99={10:F3}|bp50={11:F3}|bp99={12:F3}|ap50={13:F3}|ap99={14:F3}",
                        s.Minute, s.ValidBlocked + s.ValidAllowed, s.Errors,
                        s.WorkingSetMiB, s.PrivateMiB, s.ManagedLiveMiB,
                        s.Handles, s.Threads,
                        s.AllP50Ms, s.AllP95Ms, s.AllP99Ms,
                        s.BlockedP50Ms, s.BlockedP99Ms,
                        s.AllowedP50Ms, s.AllowedP99Ms));
                }
                File.WriteAllText(reportOut, rsb.ToString(), new UTF8Encoding(false));
            }
            catch { }

            if (last.Errors != 0)
            {
                throw new InvalidOperationException("Soak testinde " + last.Errors + " sorgu hatası oluştu! İlk hata: " + _firstErrorDetail);
            }
            if (settledGcDeltaMiB > 15.0)
            {
                throw new InvalidOperationException("Yönetilen GC bellek sızıntısı şüphesi: fark=" + settledGcDeltaMiB.ToString("F2", CultureInfo.InvariantCulture) + " MiB");
            }
            if (workingSetDeltaMiB > 40.0 && wsSlope > 2.5)
            {
                throw new InvalidOperationException("WorkingSet64 doğrusal artış/sızıntı şüphesi: fark=" + workingSetDeltaMiB.ToString("F2", CultureInfo.InvariantCulture) + " MiB");
            }
            if (handleDelta > 60 || handleSlope > 3.5)
            {
                throw new InvalidOperationException("OS Handle sızıntısı şüphesi: fark=" + handleDelta + ", eğim=" + handleSlope.ToString("F2", CultureInfo.InvariantCulture));
            }
            if (threadDelta > 24 || threadSlope > 1.5)
            {
                throw new InvalidOperationException("Thread sızıntısı şüphesi: fark=" + threadDelta + ", eğim=" + threadSlope.ToString("F2", CultureInfo.InvariantCulture));
            }

            Console.WriteLine("SONUÇ: PASS (0 sorgu hatası; bellek, OS handle ve iş parçacığı sızıntısı yok)");
        }
    }
}
