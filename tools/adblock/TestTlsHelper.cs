using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Etodpx.TestSupport
{
    // Harici arac (makecert/openssl/powershell) kullanmadan Win32 crypt32.dll + advapi32.dll ile
    // bellek ici gecici RSA-2048 self-signed TLS 1.2 sunucu sertifikasi uretir.
    internal sealed class EphemeralTlsCertificate : IDisposable
    {
        private const uint PROV_RSA_AES = 24u;
        private const uint CRYPT_NEWKEYSET = 0x00000008u;
        private const uint CRYPT_DELETEKEYSET = 0x00000010u;
        private const uint AT_KEYEXCHANGE = 1u;
        private const uint RSA2048BIT_KEY = 0x08000000u;
        private const uint X509_ASN_ENCODING = 0x00000001u;
        private const uint CERT_X500_NAME_STR = 3u;
        private const string EnhRsaAesProvider = "Microsoft Enhanced RSA and AES Cryptographic Provider";

        [StructLayout(LayoutKind.Sequential)]
        private struct CRYPTOAPI_BLOB
        {
            public uint cbData;
            public IntPtr pbData;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct CRYPT_KEY_PROV_INFO
        {
            public string pwszContainerName;
            public string pwszProvName;
            public uint dwProvType;
            public uint dwFlags;
            public uint cProvParam;
            public IntPtr rgProvParam;
            public uint dwKeySpec;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
        private struct CRYPT_ALGORITHM_IDENTIFIER
        {
            public string pszObjId;
            public CRYPTOAPI_BLOB Parameters;
        }

        [DllImport("advapi32.dll", EntryPoint = "CryptAcquireContextW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CryptAcquireContextW(
            out IntPtr phProv, string pszContainer, string pszProvider, uint dwProvType, uint dwFlags);

        [DllImport("advapi32.dll", EntryPoint = "CryptGenKey", SetLastError = true)]
        private static extern bool CryptGenKey(IntPtr hProv, uint Algid, uint dwFlags, out IntPtr phKey);

        [DllImport("advapi32.dll", EntryPoint = "CryptDestroyKey", SetLastError = true)]
        private static extern bool CryptDestroyKey(IntPtr hKey);

        [DllImport("advapi32.dll", EntryPoint = "CryptReleaseContext", SetLastError = true)]
        private static extern bool CryptReleaseContext(IntPtr hProv, uint dwFlags);

        [DllImport("crypt32.dll", EntryPoint = "CertStrToNameW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CertStrToNameW(
            uint dwCertEncodingType, string pszX500, uint dwStrType, IntPtr pvReserved,
            byte[] pbEncoded, ref uint pcbEncoded, IntPtr ppszError);

        [DllImport("crypt32.dll", EntryPoint = "CertCreateSelfSignCertificate", SetLastError = true)]
        private static extern IntPtr CertCreateSelfSignCertificate(
            IntPtr hCryptProvOrNCryptKey,
            ref CRYPTOAPI_BLOB pSubjectIssuerBlob,
            uint dwFlags,
            ref CRYPT_KEY_PROV_INFO pKeyProvInfo,
            ref CRYPT_ALGORITHM_IDENTIFIER pSignatureAlgorithm,
            IntPtr pStartTime,
            IntPtr pEndTime,
            IntPtr pExtensions);

        [DllImport("crypt32.dll", EntryPoint = "CertFreeCertificateContext", SetLastError = true)]
        private static extern bool CertFreeCertificateContext(IntPtr pCertContext);

        private readonly string _containerName;
        public X509Certificate2 Certificate { get; private set; }

        public EphemeralTlsCertificate(string commonName)
        {
            _containerName = "etodpx-ephemeral-tls-" + Guid.NewGuid().ToString("N");

            IntPtr hProv = IntPtr.Zero;
            IntPtr hKey = IntPtr.Zero;
            IntPtr pCert = IntPtr.Zero;
            GCHandle namePin = default(GCHandle);

            try
            {
                if (!CryptAcquireContextW(out hProv, _containerName, EnhRsaAesProvider, PROV_RSA_AES, CRYPT_NEWKEYSET))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "CryptAcquireContextW başarısız.");

                if (!CryptGenKey(hProv, AT_KEYEXCHANGE, RSA2048BIT_KEY, out hKey))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "CryptGenKey başarısız.");

                string x500 = "CN=" + (string.IsNullOrEmpty(commonName) ? "localhost" : commonName);
                uint cbName = 0u;
                if (!CertStrToNameW(X509_ASN_ENCODING, x500, CERT_X500_NAME_STR, IntPtr.Zero, null, ref cbName, IntPtr.Zero) || cbName == 0u)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "CertStrToNameW boyut başarısız.");

                byte[] nameBytes = new byte[cbName];
                if (!CertStrToNameW(X509_ASN_ENCODING, x500, CERT_X500_NAME_STR, IntPtr.Zero, nameBytes, ref cbName, IntPtr.Zero))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "CertStrToNameW başarısız.");

                namePin = GCHandle.Alloc(nameBytes, GCHandleType.Pinned);
                var subjectBlob = new CRYPTOAPI_BLOB
                {
                    cbData = cbName,
                    pbData = namePin.AddrOfPinnedObject()
                };

                var provInfo = new CRYPT_KEY_PROV_INFO
                {
                    pwszContainerName = _containerName,
                    pwszProvName = EnhRsaAesProvider,
                    dwProvType = PROV_RSA_AES,
                    dwFlags = 0u,
                    cProvParam = 0u,
                    rgProvParam = IntPtr.Zero,
                    dwKeySpec = AT_KEYEXCHANGE
                };

                var sigAlg = new CRYPT_ALGORITHM_IDENTIFIER
                {
                    pszObjId = "1.2.840.113549.1.1.11" // sha256RSA
                };

                pCert = CertCreateSelfSignCertificate(
                    IntPtr.Zero, ref subjectBlob, 0u, ref provInfo, ref sigAlg,
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (pCert == IntPtr.Zero)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "CertCreateSelfSignCertificate başarısız.");

                Certificate = new X509Certificate2(pCert);
            }
            finally
            {
                if (namePin.IsAllocated) namePin.Free();
                if (pCert != IntPtr.Zero) CertFreeCertificateContext(pCert);
                if (hKey != IntPtr.Zero) CryptDestroyKey(hKey);
                if (hProv != IntPtr.Zero) CryptReleaseContext(hProv, 0u);
            }
        }

        public void Dispose()
        {
            if (Certificate != null)
            {
                try { Certificate.Reset(); } catch { }
                Certificate = null;
            }

            IntPtr hProv;
            CryptAcquireContextW(out hProv, _containerName, EnhRsaAesProvider, PROV_RSA_AES, CRYPT_DELETEKEYSET);
        }
    }

    // Asenkron gecikmeli UDP ust DNS sunucusu (test ve benchmarklar icin bloklamayan Task.Delay kullanir).
    internal sealed class AsyncDelayedUdpDnsServer : IDisposable
    {
        private readonly Socket _udp;
        private readonly Thread _loop;
        private volatile bool _stopped;
        public volatile int DelayMs;
        public int QueryCount;
        public IPEndPoint EndPoint { get; private set; }

        public AsyncDelayedUdpDnsServer(IPAddress bindAddr, int delayMs)
        {
            DelayMs = delayMs;
            _udp = new Socket(bindAddr.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            _udp.Bind(new IPEndPoint(bindAddr, 0));
            EndPoint = (IPEndPoint)_udp.LocalEndPoint;
            _loop = new Thread(ReceiveLoop) { IsBackground = true };
            _loop.Start();
        }

        private void ReceiveLoop()
        {
            byte[] buf = new byte[4096];
            EndPoint any = new IPEndPoint(_udp.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
            while (!_stopped)
            {
                EndPoint remote = any;
                int n;
                try
                {
                    n = _udp.ReceiveFrom(buf, 0, buf.Length, SocketFlags.None, ref remote);
                }
                catch
                {
                    if (_stopped) return;
                    continue;
                }

                if (n < 17) continue;
                Interlocked.Increment(ref QueryCount);
                byte[] copy = new byte[n];
                Buffer.BlockCopy(buf, 0, copy, 0, n);
                EndPoint target = remote;
                int currentDelay = DelayMs;

                ReplyAfterDelayAsync(copy, target, currentDelay);
            }
        }

        private async void ReplyAfterDelayAsync(byte[] query, EndPoint remote, int delayMs)
        {
            try
            {
                if (delayMs > 0)
                    await Task.Delay(delayMs).ConfigureAwait(false);
                if (_stopped) return;
                byte[] resp = BuildStandardAResponse(query, query.Length);
                if (resp != null)
                    _udp.SendTo(resp, 0, resp.Length, SocketFlags.None, remote);
            }
            catch { }
        }

        internal static byte[] BuildStandardAResponse(byte[] query, int n)
        {
            int pos = 12;
            while (pos < n && query[pos] != 0)
            {
                int l = query[pos++];
                if (l <= 0 || l > 63 || pos + l > n) return null;
                pos += l;
            }
            if (pos + 5 > n) return null;
            int qEnd = pos + 5;
            int qtype = (query[pos + 1] << 8) | query[pos + 2];

            using (var ms = new MemoryStream(qEnd + 32))
            {
                ms.Write(query, 0, qEnd);
                byte[] buf = ms.ToArray();
                ms.Position = 0;
                buf[2] = (byte)(0x80 | (query[2] & 0x01));
                buf[3] = 0x80;
                buf[6] = 0; buf[7] = 1;
                buf[8] = buf[9] = 0;
                buf[10] = buf[11] = 0;
                ms.Write(buf, 0, buf.Length);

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
            _loop.Join(1000);
        }
    }

    // Gercek TLS 1.2 SslStream HTTP/1.1 Keep-Alive ve Transfer-Encoding: chunked destekli yerel DoH test/benchmark sunucusu.
    internal sealed class LocalTlsDohServer : IDisposable
    {
        private readonly EphemeralTlsCertificate _certHolder;
        private readonly Socket _listener;
        private readonly Thread _acceptThread;
        private readonly List<Socket> _activeClients = new List<Socket>();
        private volatile bool _stopped;

        public volatile int DelayMs;
        public volatile bool UseChunkedEncoding;
        public volatile bool ReturnHttp503;
        public volatile bool SpoofWrongQType;
        public int TlsHandshakes;
        public int HttpRequests;
        public IPEndPoint EndPoint { get; private set; }
        public string CertThumbprint { get; private set; }

        public LocalTlsDohServer(string sniHost, int delayMs)
        {
            DelayMs = delayMs;
            UseChunkedEncoding = false;
            ReturnHttp503 = false;
            SpoofWrongQType = false;
            _certHolder = new EphemeralTlsCertificate(sniHost);
            CertThumbprint = _certHolder.Certificate.Thumbprint;

            _listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            _listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _listener.Listen(128);
            EndPoint = (IPEndPoint)_listener.LocalEndPoint;

            _acceptThread = new Thread(AcceptLoop) { IsBackground = true };
            _acceptThread.Start();
        }

        public bool ValidateServerCert(object sender, X509Certificate cert, X509Chain chain, SslPolicyErrors errors)
        {
            if (cert == null) return false;
            var c2 = cert as X509Certificate2 ?? new X509Certificate2(cert);
            return string.Equals(c2.Thumbprint, CertThumbprint, StringComparison.OrdinalIgnoreCase);
        }

        public void DropActiveConnections()
        {
            lock (_activeClients)
            {
                for (int i = 0; i < _activeClients.Count; i++)
                {
                    try { _activeClients[i].Close(); } catch { }
                }
                _activeClients.Clear();
            }
        }

        private void AcceptLoop()
        {
            while (!_stopped)
            {
                Socket client;
                try { client = _listener.Accept(); }
                catch
                {
                    if (_stopped) return;
                    continue;
                }

                lock (_activeClients)
                {
                    _activeClients.Add(client);
                }
                HandleTlsClientAsync(client);
            }
        }

        private async void HandleTlsClientAsync(Socket client)
        {
            try
            {
                client.NoDelay = true;
                using (var net = new NetworkStream(client, true))
                using (var ssl = new SslStream(net, false))
                {
                    await ssl.AuthenticateAsServerAsync(_certHolder.Certificate, false, SslProtocols.Tls12, false).ConfigureAwait(false);
                    Interlocked.Increment(ref TlsHandshakes);

                    byte[] readBuf = new byte[8192];
                    int bufPos = 0;
                    int bufLen = 0;

                    while (!_stopped)
                    {
                        // HTTP basligini oku
                        byte[] hdrScratch = new byte[4096];
                        int hdrLen = 0;
                        int hdrEnd = -1;

                        while (hdrEnd < 0)
                        {
                            if (bufPos >= bufLen)
                            {
                                int r = await ssl.ReadAsync(readBuf, 0, readBuf.Length).ConfigureAwait(false);
                                if (r <= 0) return;
                                bufPos = 0;
                                bufLen = r;
                            }
                            while (bufPos < bufLen)
                            {
                                byte b = readBuf[bufPos++];
                                hdrScratch[hdrLen++] = b;
                                if (hdrLen >= 4 &&
                                    hdrScratch[hdrLen - 4] == (byte)'\r' &&
                                    hdrScratch[hdrLen - 3] == (byte)'\n' &&
                                    hdrScratch[hdrLen - 2] == (byte)'\r' &&
                                    hdrScratch[hdrLen - 1] == (byte)'\n')
                                {
                                    hdrEnd = hdrLen;
                                    break;
                                }
                            }
                        }

                        string headers = Encoding.ASCII.GetString(hdrScratch, 0, hdrEnd);
                        int contentLen = 0;
                        bool wantClose = false;
                        string[] lines = headers.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
                        for (int i = 1; i < lines.Length; i++)
                        {
                            int c = lines[i].IndexOf(':');
                            if (c <= 0) continue;
                            string k = lines[i].Substring(0, c).Trim();
                            string v = lines[i].Substring(c + 1).Trim();
                            if (string.Equals(k, "Content-Length", StringComparison.OrdinalIgnoreCase))
                                int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out contentLen);
                            else if (string.Equals(k, "Connection", StringComparison.OrdinalIgnoreCase) &&
                                     v.IndexOf("close", StringComparison.OrdinalIgnoreCase) >= 0)
                                wantClose = true;
                        }

                        if (contentLen <= 0 || contentLen > 4096) return;
                        byte[] dnsQuery = new byte[contentLen];
                        int bodyRead = 0;
                        while (bodyRead < contentLen)
                        {
                            if (bufPos < bufLen)
                            {
                                int take = Math.Min(bufLen - bufPos, contentLen - bodyRead);
                                Buffer.BlockCopy(readBuf, bufPos, dnsQuery, bodyRead, take);
                                bufPos += take;
                                bodyRead += take;
                                continue;
                            }
                            int r = await ssl.ReadAsync(readBuf, 0, readBuf.Length).ConfigureAwait(false);
                            if (r <= 0) return;
                            bufPos = 0;
                            bufLen = r;
                        }

                        Interlocked.Increment(ref HttpRequests);
                        int delay = DelayMs;
                        if (delay > 0)
                            await Task.Delay(delay).ConfigureAwait(false);

                        if (ReturnHttp503)
                        {
                            byte[] errBytes = Encoding.ASCII.GetBytes(
                                "HTTP/1.1 503 Service Unavailable\r\n" +
                                "Content-Length: 0\r\n" +
                                "Connection: keep-alive\r\n\r\n");
                            await ssl.WriteAsync(errBytes, 0, errBytes.Length).ConfigureAwait(false);
                            await ssl.FlushAsync().ConfigureAwait(false);
                            continue;
                        }

                        byte[] queryForReply = dnsQuery;
                        if (SpoofWrongQType && dnsQuery.Length >= 17)
                        {
                            queryForReply = (byte[])dnsQuery.Clone();
                            queryForReply[queryForReply.Length - 3] = 16; // TXT (QTYPE uyusmazligi)
                        }

                        byte[] dnsResp = AsyncDelayedUdpDnsServer.BuildStandardAResponse(queryForReply, queryForReply.Length);
                        if (dnsResp == null) return;

                        string connVal = wantClose ? "close" : "keep-alive";
                        byte[] outBytes;

                        if (UseChunkedEncoding)
                        {
                            // Parcali (chunked + uzanti + trailer) HTTP/1.1 yaniti uret.
                            int split1 = Math.Min(7, dnsResp.Length);
                            int split2 = Math.Min(9, dnsResp.Length - split1);
                            int split3 = dnsResp.Length - split1 - split2;

                            using (var ms = new MemoryStream())
                            {
                                byte[] h = Encoding.ASCII.GetBytes(
                                    "HTTP/1.1 200 OK\r\n" +
                                    "Content-Type: application/dns-message\r\n" +
                                    "Transfer-Encoding: chunked\r\n" +
                                    "Connection: " + connVal + "\r\n\r\n");
                                ms.Write(h, 0, h.Length);

                                WriteChunk(ms, dnsResp, 0, split1, ";ext=alpha");
                                if (split2 > 0) WriteChunk(ms, dnsResp, split1, split2, "");
                                if (split3 > 0) WriteChunk(ms, dnsResp, split1 + split2, split3, "");

                                byte[] endChunk = Encoding.ASCII.GetBytes("0\r\nX-Doh-Trailer: ok\r\n\r\n");
                                ms.Write(endChunk, 0, endChunk.Length);
                                outBytes = ms.ToArray();
                            }
                        }
                        else
                        {
                            string respHdr =
                                "HTTP/1.1 200 OK\r\n" +
                                "Content-Type: application/dns-message\r\n" +
                                "Content-Length: " + dnsResp.Length.ToString(CultureInfo.InvariantCulture) + "\r\n" +
                                "Connection: " + connVal + "\r\n\r\n";
                            byte[] hb = Encoding.ASCII.GetBytes(respHdr);
                            outBytes = new byte[hb.Length + dnsResp.Length];
                            Buffer.BlockCopy(hb, 0, outBytes, 0, hb.Length);
                            Buffer.BlockCopy(dnsResp, 0, outBytes, hb.Length, dnsResp.Length);
                        }

                        await ssl.WriteAsync(outBytes, 0, outBytes.Length).ConfigureAwait(false);
                        await ssl.FlushAsync().ConfigureAwait(false);
                        if (wantClose) return;
                    }
                }
            }
            catch
            {
            }
            finally
            {
                lock (_activeClients)
                {
                    _activeClients.Remove(client);
                }
            }
        }

        private static void WriteChunk(MemoryStream ms, byte[] data, int offset, int count, string ext)
        {
            if (count <= 0) return;
            byte[] pre = Encoding.ASCII.GetBytes(count.ToString("x", CultureInfo.InvariantCulture) + ext + "\r\n");
            ms.Write(pre, 0, pre.Length);
            ms.Write(data, offset, count);
            ms.WriteByte((byte)'\r');
            ms.WriteByte((byte)'\n');
        }

        public void Dispose()
        {
            _stopped = true;
            try { _listener.Close(); } catch { }
            DropActiveConnections();
            _acceptThread.Join(1000);
            _certHolder.Dispose();
        }
    }
}
