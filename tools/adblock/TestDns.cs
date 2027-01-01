using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Etodpx.AdBlock;

namespace Etodpx.Test
{
    internal static class TestDns
    {
        private static int passed;
        private static void Check(bool ok, string test)
        {
            if (!ok) throw new Exception(test);
            Console.WriteLine("  [OK] " + test);
            passed++;
        }

        private static void Throws<T>(Action action, string test) where T : Exception
        {
            try { action(); }
            catch (T) { Check(true, test); return; }
            throw new Exception(test);
        }

        private sealed class Policy : IDnsPolicy
        {
            internal bool Changed, FailApply, FailRestore;
            internal int ApplyCount, RestoreCount;
            public void Apply(DomainRules rules)
            {
                ApplyCount++;
                Changed = true;
                if (FailApply) throw new IOException();
            }
            public void Restore()
            {
                RestoreCount++;
                if (FailRestore) throw new IOException();
                Changed = false;
            }
        }

        private static byte[] Question(string name, byte type)
        {
            using (var buffer = new MemoryStream())
            {
                byte[] head = { 42, 98, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
                buffer.Write(head, 0, head.Length);
                foreach (string label in name.Split('.'))
                {
                    byte[] bytes = Encoding.ASCII.GetBytes(label);
                    buffer.WriteByte((byte)bytes.Length);
                    buffer.Write(bytes, 0, bytes.Length);
                }
                byte[] end = { 0, 0, type, 0, 1 };
                buffer.Write(end, 0, end.Length);
                return buffer.ToArray();
            }
        }

        private static byte[] Query(IPEndPoint target, bool tcp, byte[] data)
        {
            if (!tcp)
            {
                using (var client = new UdpClient(target.AddressFamily))
                {
                    client.Client.ReceiveTimeout = 2000;
                    client.Connect(target);
                    client.Send(data, data.Length);
                    return client.Receive(ref target);
                }
            }
            using (var client = new TcpClient(target.AddressFamily))
            {
                client.ReceiveTimeout = 2000;
                client.Connect(target);
                using (var stream = client.GetStream())
                using (var reader = new BinaryReader(stream))
                {
                    stream.WriteByte((byte)(data.Length >> 8));
                    stream.WriteByte((byte)data.Length);
                    stream.Write(data, 0, data.Length);
                    int size = reader.ReadByte() * 256 + reader.ReadByte();
                    return reader.ReadBytes(size);
                }
            }
        }

        private static void CheckReplies(DomainRules rules, IPAddress address)
        {
            using (var sink = new DnsSink(rules, address, 0))
            {
                var target = new IPEndPoint(address, sink.Port);
                foreach (bool tcp in new[] { false, true })
                foreach (byte type in new byte[] { 1, 28 })
                {
                    string description = address + (tcp ? " TCP " : " UDP ") + (type == 1 ? "A" : "AAAA");
                    byte[] q = Question("b.AnNoY.test", type);
                    byte[] reply = Query(target, tcp, q);
                    q[2] = 0x81;
                    q[3] = 0x83;
                    Check(Convert.ToBase64String(reply) == Convert.ToBase64String(q), description + " NXDOMAIN");
                    Check(Query(target, tcp, Question("ok.annoy.test", type))[3] == 0x85, description + " aktarım yok");
                }

                byte[] query = Question("annoy.test", 1);
                for (int i = 0; i < query.Length; i++)
                    if (sink.Reply(query, i) != 0) throw new Exception("Kesik sorgu kabul edildi.");
                Check(true, "Kesik sorgular");
                query[12] = 0xc0;
                Check(sink.Reply(query, query.Length) == 0, "Geçersiz soru işaretçisi");
                query = Question("annoy.test", 1);
                query[5] = 2;
                Check(sink.Reply(query, query.Length) == 0, "Çoklu soru");
                query[5] = 1;
                query[2] = 0x81;
                Check(sink.Reply(query, query.Length) == 0, "Yanıta yanıt gönderilmez");
                query[2] = 1;
                query[11] = 1;
                int questionLength = query.Length;
                Array.Resize(ref query, questionLength + 11);
                query[questionLength + 2] = 41;
                query[questionLength + 3] = 16;
                Check(sink.Reply(query, query.Length) == questionLength && query[11] == 0, "EDNS kaydı yansıtılmaz");
            }
        }

        private static void Lifecycle(DomainRules rules)
        {
            var policy = new Policy();
            using (var occupied = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
            {
                occupied.ExclusiveAddressUse = true;
                occupied.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                occupied.Listen(1);
                int port = ((IPEndPoint)occupied.LocalEndPoint).Port;
                using (var ads = new AdBlocker(policy, port))
                {
                    Throws<SocketException>(() => ads.Start(rules), "TCP port çakışması");
                    Check(!ads.IsRunning && policy.ApplyCount == 0, "Port doluyken DNS değişmez");
                    using (var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, port)))
                        Check(true, "Kısmi açılış UDP portunu bıraktı");
                }
            }
            using (var ads = new AdBlocker(policy, 0))
            {
                policy.FailApply = true;
                Throws<IOException>(() => ads.Start(rules), "Yarım kalan işlem");
                Check(!policy.Changed && !ads.IsRunning && policy.RestoreCount == 1, "Yarım işlem geri alındı");
                policy.FailApply = false;
                ads.Start(rules);
                ads.Start(rules);
                Check(ads.IsRunning && policy.ApplyCount == 2, "Tekrarlanan açılış");
                policy.FailRestore = true;
                Throws<IOException>(ads.Stop, "Kaldırma hatası");
                Check(ads.Pending && !ads.IsRunning &&
                    Query(new IPEndPoint(IPAddress.Loopback, ads.Port), false, Question("annoy.test", 1))[3] == 0x83,
                    "Geri alma hatasında dinleyici korunur, durum açık gösterilmez");
                policy.FailRestore = false;
                ads.Stop();
                ads.Stop();
                Check(!ads.IsRunning && !ads.Pending && !policy.Changed, "Geri alma yeniden denenebilir");
                ads.Start(rules);
                Check(ads.IsRunning && policy.Changed, "Yeniden başlatma");
            }
            Check(!policy.Changed, "Çıkışta geri alma");
        }

        private static void CheckTerminal()
        {
            var info = new ProcessStartInfo(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                "etodpx-terminal.exe"), "--izole") {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8
            };
            using (var terminal = Process.Start(info))
            {
                terminal.StandardInput.WriteLine("2121q");
                terminal.StandardInput.Close();
                if (!terminal.WaitForExit(5000))
                {
                    terminal.Kill();
                    throw new TimeoutException("Terminal kapanmadı.");
                }
                var output = terminal.StandardOutput.ReadToEnd();
                int pos = 0;
                foreach (string state in new[] { "KAPALI/KAPALI", "KAPALI/AÇIK", "AÇIK/AÇIK", "AÇIK/KAPALI", "KAPALI/KAPALI" })
                {
                    var pair = state.Split('/');
                    string dpiSlider = pair[0] == "AÇIK" ? "\u2591\u2591\u2591\u2591\u2591\u2591\u2588\u2588" : "\u2588\u2588\u2591\u2591\u2591\u2591\u2591\u2591";
                    string adSlider = pair[1] == "AÇIK" ? "\u2591\u2591\u2591\u2591\u2591\u2591\u2588\u2588" : "\u2588\u2588\u2591\u2591\u2591\u2591\u2591\u2591";
                    string normalizedLine =
                        "       \u2502   1   " + "DPI".PadRight(28) + pair[0].PadLeft(6) + "   " + dpiSlider + "\n" +
                        "       \u2502\n" +
                        "       \u2502   2   " + "DNS AdBlocker".PadRight(28) + pair[1].PadLeft(6) + "   " + adSlider;
                    string normalizedOutput = output.Replace("\r\n", "\n");
                    pos = normalizedOutput.IndexOf(normalizedLine, pos, StringComparison.Ordinal);
                    Check(pos >= 0, "İzole terminal " + state);
                    pos += normalizedLine.Length;
                }
                Check(terminal.ExitCode == 0, "Terminal çıkışı");
            }
        }

        private static int Main()
        {
            Console.OutputEncoding = Encoding.UTF8;
            try
            {
                var rules = new DomainRules(new[] { "# yorum", " Annoy.Test. # engel", "foo.annoy.test",
                    "!ok.annoy.test", "nested.ok.annoy.test", "!other.test" });
                Check(rules.Blocks("annoy.test") && rules.Blocks("x.Y.ANNOY.TEST"), "Alt alan ve harf duyarsızlığı");
                Check(!rules.Blocks("notannoy.test") && !rules.Blocks("annoy.test.org"), "Nokta sınırı");
                Check(!rules.Blocks("ok.annoy.test") && !rules.Blocks("nested.ok.annoy.test"), "İzin önceliği");
                Check(rules.Namespaces(false) == "annoy.test,.annoy.test" &&
                    rules.Namespaces(true) == "ok.annoy.test,.ok.annoy.test", "Gereksiz Windows kuralları elendi");
                foreach (string bad in new[] { "", "foo", "127.0.0.1", "a..test", "*.test", "a.test;exit", "-a.test", new string('x', 64) + ".test" })
                    Throws<InvalidDataException>(() => new DomainRules(new[] { bad }), "Geçersiz liste reddedildi");
                Throws<ArgumentException>(() => new DnsSink(rules, IPAddress.Any, 0), "Yerel ağda dinleme engellendi");
                CheckReplies(rules, IPAddress.Loopback);
                CheckReplies(rules, IPAddress.IPv6Loopback);
                Lifecycle(rules);
                var bridge = new WindowsPolicy();
                bridge.Apply(rules);
                bridge.Restore();
                Check(true, "PowerShell ile sahte ilke iletişimi");
                Throws<InvalidOperationException>(() => bridge.Apply(new DomainRules(new[] { "bad.test" })),
                    "PowerShell hatası terminale iletildi");
                CheckTerminal();
                Console.WriteLine("DNS testleri geçti: " + passed);
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }
    }
}
