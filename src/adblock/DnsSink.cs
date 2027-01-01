using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Etodpx.AdBlock
{
    // Yerel DNS filtreleme yanitlayicisi ve vekili.
    // Yalnizca loopback (127.0.0.1 / ::1) uzerinde UDP ve TCP dinler.
    // Soket taniticilari HANDLE_FLAG_INHERIT = 0 ile alt sureclerden yalitilir.
    // Izinli sorgulari SemaphoreSlim(128) (gercek ust I/O tamamlanana dek tutulur) ve kesin 1200 ms sure butcesiyle iletir.
    internal sealed class DnsSink : IDisposable
    {
        private const int MaxQueryBytes = 4096;
        private const int MaxTcpResponseBytes = 65535;
        private const int MaxConcurrentUpstreams = 128;
        private const int MaxConcurrentTcpClients = 64;
        private const int TcpClientTimeoutMs = 1500;
        internal const int UpstreamBudgetMs = 1200;

        private DomainRules _rules;
        private readonly IDnsUpstream _upstream;
        private readonly Socket _udp, _tcp;
        private readonly Thread _datagrams, _connections;
        private readonly SemaphoreSlim _upstreamLimiter = new SemaphoreSlim(MaxConcurrentUpstreams, MaxConcurrentUpstreams);
        private readonly CancellationTokenSource _stopCts = new CancellationTokenSource();
        private volatile bool _stopped;
        private int _activeTcpClients;

        internal int Port { get; private set; }
        internal volatile bool FailedState;
        internal event Action Failed;

        internal IntPtr UdpSocketHandle { get { return _udp == null ? IntPtr.Zero : _udp.Handle; } }
        internal IntPtr TcpSocketHandle { get { return _tcp == null ? IntPtr.Zero : _tcp.Handle; } }
        internal int AvailableUpstreamSlots { get { return _upstreamLimiter.CurrentCount; } }

        internal DnsSink(DomainRules rules, IPAddress address, int port)
            : this(rules, address, port, null)
        {
        }

        internal DnsSink(DomainRules rules, IPAddress address, int port, IDnsUpstream upstream)
        {
            if (rules == null) throw new ArgumentNullException("rules");
            if (address == null || !IPAddress.IsLoopback(address))
                throw new ArgumentException("Yalnızca yerel adres kullanılabilir.");

            _rules = rules;
            _upstream = upstream;
            try
            {
                _udp = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                Win32HandleIsolation.DisableInheritance(_udp);
                _udp.ExclusiveAddressUse = true;
                _udp.Bind(new IPEndPoint(address, port));
                Port = ((IPEndPoint)_udp.LocalEndPoint).Port;

                _tcp = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                Win32HandleIsolation.DisableInheritance(_tcp);
                _tcp.ExclusiveAddressUse = true;
                _tcp.Bind(new IPEndPoint(address, Port));
                _tcp.Listen(64);

                _datagrams = StartWorker(ReceiveDatagrams);
                _connections = StartWorker(ReceiveConnections);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal DomainRules CurrentRules
        {
            get { return Interlocked.CompareExchange(ref _rules, null, null); }
        }

        // Kesintisiz (sifir paket kayipli) atomik kural degisimi.
        internal void UpdateRules(DomainRules newRules)
        {
            if (newRules == null) throw new ArgumentNullException("newRules");
            Interlocked.Exchange(ref _rules, newRules);
        }

        private Thread StartWorker(ThreadStart work)
        {
            var thread = new Thread(delegate()
            {
                try { work(); }
                catch (Exception)
                {
                    if (_stopped) return;
                    FailedState = true;
                    Action failed = Failed;
                    if (failed != null) failed();
                }
            });
            thread.IsBackground = true;
            thread.Start();
            return thread;
        }

        private void ReceiveDatagrams()
        {
            byte[] data = new byte[MaxQueryBytes];
            byte[] qnameScratch = new byte[256];
            EndPoint anyLoopback = new IPEndPoint(_udp.AddressFamily == AddressFamily.InterNetworkV6
                ? IPAddress.IPv6Any : IPAddress.Any, 0);

            while (!_stopped)
            {
                EndPoint peer = anyLoopback;
                int n;
                try
                {
                    n = _udp.ReceiveFrom(data, 0, data.Length, SocketFlags.None, ref peer);
                }
                catch (SocketException e)
                {
                    if (_stopped) return;
                    if (e.SocketErrorCode == SocketError.MessageSize ||
                        e.SocketErrorCode == SocketError.ConnectionReset ||
                        e.SocketErrorCode == SocketError.Interrupted)
                        continue;
                    throw;
                }
                catch (ObjectDisposedException)
                {
                    if (_stopped) return;
                    throw;
                }

                IPEndPoint remote = peer as IPEndPoint;
                if (remote == null || !IPAddress.IsLoopback(remote.Address)) continue;

                bool needsUpstream;
                int localLen = EvaluateQuery(data, n, qnameScratch, out needsUpstream);
                if (!needsUpstream)
                {
                    if (localLen > 0) TrySendUdp(data, localLen, remote);
                    continue;
                }

                // Eszamanli ust sorgu siniri (128): asim halinde kuyruga sokmadan aninda SERVFAIL dondur.
                if (!_upstreamLimiter.Wait(0))
                {
                    int failLen = BuildLocalRcodeReply(data, localLen, 2); // SERVFAIL
                    if (failLen > 0) TrySendUdp(data, failLen, remote);
                    continue;
                }

                byte[] queryCopy = new byte[n];
                Buffer.BlockCopy(data, 0, queryCopy, 0, n);
                int questionEnd = localLen;
                IPEndPoint replyTarget = remote;

                // ThreadPool is parcacigini bloklamayan asenkron I/O akisi.
                ForwardUdpNonBlockingAsync(queryCopy, questionEnd, replyTarget);
            }
        }

        private async void ForwardUdpNonBlockingAsync(byte[] queryCopy, int questionEnd, IPEndPoint replyTarget)
        {
            if (_stopped)
            {
                ReleaseLimiterSafe();
                return;
            }

            try
            {
                byte[] resp = new byte[MaxQueryBytes];
                int respLen = await ExecuteWithBudgetReleasingLimiterAsync(queryCopy, queryCopy.Length, false, resp)
                    .ConfigureAwait(false);
                if (respLen >= 12)
                {
                    TrySendUdp(resp, respLen, replyTarget);
                }
                else
                {
                    int sf = BuildLocalRcodeReply(queryCopy, questionEnd, 2); // SERVFAIL
                    if (sf > 0) TrySendUdp(queryCopy, sf, replyTarget);
                }
            }
            catch
            {
                int sf = BuildLocalRcodeReply(queryCopy, questionEnd, 2);
                if (sf > 0) TrySendUdp(queryCopy, sf, replyTarget);
            }
        }

        // Kesin 1200 ms toplam sure butcesi + gercek I/O omrune bagli semafor salimi:
        // Zaman asimi doldugunda istemciye aninda 0 (SERVFAIL) donulur, ancak _upstreamLimiter yuvasi
        // iptal edilen forwardTask gercekten tamamlanip soketi kapanana kadar serbest birakilmaz.
        private async Task<int> ExecuteWithBudgetReleasingLimiterAsync(
            byte[] query, int queryLen, bool preferTcp, byte[] resp)
        {
            var cts = new CancellationTokenSource();
            CancellationToken token = cts.Token;
            int ctsRefs = 2; // 1: bu metot cercevesi, 1: forwardTask omru
            int limiterReleased = 0;

            Action releaseCtsRef = delegate
            {
                if (Interlocked.Decrement(ref ctsRefs) == 0)
                {
                    try { cts.Dispose(); } catch { }
                }
            };

            Action releaseLimiterOnce = delegate
            {
                if (Interlocked.Exchange(ref limiterReleased, 1) == 0)
                {
                    ReleaseLimiterSafe();
                }
            };

            Task<int> forwardTask;
            try
            {
                forwardTask = _upstream.ForwardAsync(query, queryLen, preferTcp, resp, token);
            }
            catch
            {
                releaseLimiterOnce();
                try { cts.Dispose(); } catch { }
                throw;
            }

            if (forwardTask == null)
            {
                releaseLimiterOnce();
                try { cts.Dispose(); } catch { }
                return 0;
            }

            Task ignoredCont = forwardTask.ContinueWith(
                delegate(Task<int> t)
                {
                    Exception ignoredEx = t.Exception;
                    releaseLimiterOnce();
                    releaseCtsRef();
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            if (ignoredCont == null) { }

            try
            {
                if (!forwardTask.IsCompleted)
                {
                    Task timeoutTask = Task.Delay(UpstreamBudgetMs, token);
                    Task completed = await Task.WhenAny(forwardTask, timeoutTask).ConfigureAwait(false);
                    if (completed != forwardTask)
                    {
                        try { cts.Cancel(); } catch { }
                        return 0;
                    }
                }

                return await forwardTask.ConfigureAwait(false);
            }
            finally
            {
                // Hizli tamamlanan sorgularda da bekleyen Task.Delay zamanlayicisini aninda iptal et.
                try { cts.Cancel(); } catch { }
                releaseCtsRef();
            }
        }

        private async Task<int> ExecuteWithBudgetStandaloneAsync(
            byte[] query, int queryLen, bool preferTcp, byte[] resp)
        {
            var cts = new CancellationTokenSource();
            CancellationToken token = cts.Token;
            int ctsRefs = 2;

            Action releaseCtsRef = delegate
            {
                if (Interlocked.Decrement(ref ctsRefs) == 0)
                {
                    try { cts.Dispose(); } catch { }
                }
            };

            Task<int> forwardTask;
            try
            {
                forwardTask = _upstream.ForwardAsync(query, queryLen, preferTcp, resp, token);
            }
            catch
            {
                try { cts.Dispose(); } catch { }
                throw;
            }

            Task ignoredCont = forwardTask.ContinueWith(
                delegate(Task<int> t)
                {
                    Exception ignoredEx = t.Exception;
                    releaseCtsRef();
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            if (ignoredCont == null) { }

            try
            {
                if (!forwardTask.IsCompleted)
                {
                    Task timeoutTask = Task.Delay(UpstreamBudgetMs, token);
                    Task completed = await Task.WhenAny(forwardTask, timeoutTask).ConfigureAwait(false);
                    if (completed != forwardTask)
                    {
                        try { cts.Cancel(); } catch { }
                        return 0;
                    }
                }
                return await forwardTask.ConfigureAwait(false);
            }
            finally
            {
                try { cts.Cancel(); } catch { }
                releaseCtsRef();
            }
        }

        private void ReleaseLimiterSafe()
        {
            try { _upstreamLimiter.Release(); }
            catch (ObjectDisposedException) { }
            catch (SemaphoreFullException) { }
        }

        private void TrySendUdp(byte[] buffer, int length, EndPoint target)
        {
            if (_stopped) return;
            try { _udp.SendTo(buffer, 0, length, SocketFlags.None, target); }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }

        private void ReceiveConnections()
        {
            while (!_stopped)
            {
                Socket peer;
                try
                {
                    peer = _tcp.Accept();
                }
                catch (SocketException)
                {
                    if (_stopped) return;
                    throw;
                }
                catch (ObjectDisposedException)
                {
                    if (_stopped) return;
                    throw;
                }

                Win32HandleIsolation.DisableInheritance(peer);

                IPEndPoint remote = peer.RemoteEndPoint as IPEndPoint;
                if (remote == null || !IPAddress.IsLoopback(remote.Address))
                {
                    try { peer.Close(); } catch { }
                    continue;
                }

                if (Interlocked.Increment(ref _activeTcpClients) > MaxConcurrentTcpClients)
                {
                    Interlocked.Decrement(ref _activeTcpClients);
                    try { peer.Close(); } catch { }
                    continue;
                }

                HandleTcpClientNonBlockingAsync(peer);
            }
        }

        private async void HandleTcpClientNonBlockingAsync(Socket peer)
        {
            try
            {
                peer.NoDelay = true;
                using (var stream = new NetworkStream(peer, false))
                {
                    byte[] prefix = new byte[2];
                    byte[] queryBuf = new byte[MaxQueryBytes];
                    byte[] qnameScratch = new byte[256];

                    for (int reqCount = 0; reqCount < 32 && !_stopped; reqCount++)
                    {
                        bool readHeaderOk = await ReadTcpExactWithTimeoutAsync(peer, stream, prefix, 2, TcpClientTimeoutMs, _stopCts.Token).ConfigureAwait(false);
                        if (!readHeaderOk) break;

                        int queryLen = (prefix[0] << 8) | prefix[1];
                        if (queryLen < 17 || queryLen > MaxQueryBytes) break;

                        bool readBodyOk = await ReadTcpExactWithTimeoutAsync(peer, stream, queryBuf, queryLen, TcpClientTimeoutMs, _stopCts.Token).ConfigureAwait(false);
                        if (!readBodyOk) break;

                        bool needsUpstream;
                        int localLen = EvaluateQuery(queryBuf, queryLen, qnameScratch, out needsUpstream);
                        byte[] outBuf;
                        int outLen;

                        if (!needsUpstream)
                        {
                            if (localLen <= 0) break;
                            outBuf = queryBuf;
                            outLen = localLen;
                        }
                        else
                        {
                            if (!_upstreamLimiter.Wait(0))
                            {
                                outLen = BuildLocalRcodeReply(queryBuf, localLen, 2);
                                outBuf = queryBuf;
                            }
                            else
                            {
                                // Sorgu basina AYRI yanit tamponu: zaman asimina ugrayan eski bir sorgu
                                // gecikmeli tamamlansa bile ayni TCP akisindaki yeni sorgunun yanitini bozamaz.
                                byte[] queryCopy = new byte[queryLen];
                                Buffer.BlockCopy(queryBuf, 0, queryCopy, 0, queryLen);
                                byte[] isolatedResp = new byte[MaxTcpResponseBytes];

                                int respLen = await ExecuteWithBudgetReleasingLimiterAsync(
                                    queryCopy, queryLen, true, isolatedResp).ConfigureAwait(false);
                                if (respLen >= 12)
                                {
                                    outBuf = isolatedResp;
                                    outLen = respLen;
                                }
                                else
                                {
                                    outLen = BuildLocalRcodeReply(queryBuf, localLen, 2);
                                    outBuf = queryBuf;
                                }
                            }
                        }

                        if (outLen <= 0) break;
                        byte[] outFrame = new byte[2 + outLen];
                        outFrame[0] = (byte)(outLen >> 8);
                        outFrame[1] = (byte)outLen;
                        Buffer.BlockCopy(outBuf, 0, outFrame, 2, outLen);

                        bool wroteOk = await WriteTcpWithTimeoutAsync(peer, stream, outFrame, outFrame.Length, TcpClientTimeoutMs, _stopCts.Token).ConfigureAwait(false);
                        if (!wroteOk) break;
                    }
                }
            }
            catch
            {
            }
            finally
            {
                try { peer.Dispose(); } catch { }
                Interlocked.Decrement(ref _activeTcpClients);
            }
        }

        private static async Task<bool> ReadTcpExactWithTimeoutAsync(
            Socket peer, Stream stream, byte[] buf, int count, int timeoutMs, CancellationToken stopCt)
        {
            if (stopCt.IsCancellationRequested) return false;
            try
            {
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(stopCt))
                {
                    cts.CancelAfter(timeoutMs);
                    using (cts.Token.Register(delegate { try { peer.Close(); } catch { } }))
                    {
                        int pos = 0;
                        while (pos < count)
                        {
                            int n = await stream.ReadAsync(buf, pos, count - pos, cts.Token).ConfigureAwait(false);
                            if (n <= 0) return false;
                            pos += n;
                        }
                        return true;
                    }
                }
            }
            catch
            {
                return false;
            }
        }

        private static async Task<bool> WriteTcpWithTimeoutAsync(
            Socket peer, Stream stream, byte[] buf, int count, int timeoutMs, CancellationToken stopCt)
        {
            if (stopCt.IsCancellationRequested) return false;
            try
            {
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(stopCt))
                {
                    cts.CancelAfter(timeoutMs);
                    using (cts.Token.Register(delegate { try { peer.Close(); } catch { } }))
                    {
                        await stream.WriteAsync(buf, 0, count, cts.Token).ConfigureAwait(false);
                        return true;
                    }
                }
            }
            catch
            {
                return false;
            }
        }

        // Yerel karari dogrudan test etmek icin senkron yardimci (ust sunucu yokken NXDOMAIN / REFUSED).
        internal int Reply(byte[] data, int n)
        {
            byte[] scratch = new byte[256];
            bool needsUpstream;
            int res = EvaluateQuery(data, n, scratch, out needsUpstream);
            if (!needsUpstream) return res;

            byte[] resp = new byte[MaxQueryBytes];
            int forwarded = ExecuteWithBudgetStandaloneAsync(data, n, false, resp).GetAwaiter().GetResult();
            if (forwarded >= 12 && forwarded <= data.Length)
            {
                Buffer.BlockCopy(resp, 0, data, 0, forwarded);
                return forwarded;
            }
            return BuildLocalRcodeReply(data, res, 2);
        }

        // Sorguyu dogrular. Gecersizse 0 doner.
        // Engellenmisse veya upstream yoksa data icine yaniti yazar ve uzunlugunu doner (needsUpstream = false).
        // Izinliyse ve upstream varsa needsUpstream = true ve soru bolumu sonunu (pos + 5) doner.
        private int EvaluateQuery(byte[] data, int n, byte[] qnameBuf, out bool needsUpstream)
        {
            needsUpstream = false;
            if (data == null || qnameBuf == null || qnameBuf.Length < 256 ||
                n < 17 || n > MaxQueryBytes || n > data.Length)
                return 0;

            if ((data[2] & 0xFE) != 0 ||
                data[4] != 0 || data[5] != 1 ||
                data[6] != 0 || data[7] != 0 ||
                data[8] != 0 || data[9] != 0)
                return 0;

            int pos = 12;
            int nameLen = 0;
            bool hasHighByte = false;

            while (pos < n && data[pos] != 0)
            {
                int labelLen = data[pos++];
                if (labelLen <= 0 || labelLen > 63 || pos + labelLen > n || pos + labelLen > 266)
                    return 0;

                if (nameLen > 0)
                {
                    if (nameLen >= 253) return 0;
                    qnameBuf[nameLen++] = (byte)'.';
                }

                if (nameLen + labelLen > 253) return 0;

                for (int i = 0; i < labelLen; i++)
                {
                    byte b = data[pos++];
                    if (b <= 32 || b == 127 || b == (byte)'.') return 0;
                    if (b >= 128)
                    {
                        hasHighByte = true;
                        qnameBuf[nameLen++] = b;
                    }
                    else if (b >= (byte)'A' && b <= (byte)'Z')
                    {
                        qnameBuf[nameLen++] = (byte)(b + 32);
                    }
                    else
                    {
                        qnameBuf[nameLen++] = b;
                    }
                }
            }

            if (pos + 5 > n || data[pos] != 0) return 0;

            int qclass = (data[pos + 3] << 8) | data[pos + 4];
            if (qclass != 1 && qclass != 255) return 0;

            int questionEnd = pos + 5;
            DomainRules activeRules = CurrentRules;
            bool blocked;

            if (nameLen == 0)
            {
                blocked = false;
            }
            else if (hasHighByte)
            {
                string rawName;
                try { rawName = Encoding.UTF8.GetString(qnameBuf, 0, nameLen); }
                catch { return 0; }
                blocked = activeRules != null && activeRules.Blocks(rawName);
            }
            else
            {
                blocked = activeRules != null && activeRules.BlocksAsciiLower(qnameBuf, 0, nameLen);
            }

            if (blocked)
            {
                return BuildLocalRcodeReply(data, questionEnd, 3); // NXDOMAIN (0x83)
            }

            if (_upstream == null)
            {
                return BuildLocalRcodeReply(data, questionEnd, 5); // REFUSED (0x85)
            }

            needsUpstream = true;
            return questionEnd;
        }

        private static int BuildLocalRcodeReply(byte[] data, int questionEnd, byte rcode)
        {
            if (questionEnd < 17 || questionEnd > data.Length) return 0;
            data[2] |= 0x80; // QR = 1, RD korunur
            data[3] = (byte)(0x80 | (data[3] & 0x10) | (rcode & 0x0F)); // RA = 1, CD korunur
            data[6] = data[7] = 0;
            data[8] = data[9] = 0;
            data[10] = data[11] = 0;
            return questionEnd;
        }

        public void Dispose()
        {
            _stopped = true;
            try { _stopCts.Cancel(); } catch { }
            try { if (_udp != null) _udp.Close(); } catch { }
            try { if (_tcp != null) _tcp.Close(); } catch { }
            try { if (_datagrams != null) _datagrams.Join(1500); } catch { }
            try { if (_connections != null) _connections.Join(1500); } catch { }
        }
    }
}
