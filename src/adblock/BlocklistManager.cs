using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Etodpx.AdBlock
{
    internal interface IBlocklistFetcher
    {
        // Icerigi hedef akisa indirir; beklenen Content-Length varsa (>0) veya bilinmiyorsa (-1) doner.
        long Download(string url, Stream destination, long maxBytes);
    }

    internal sealed class HttpBlocklistFetcher : IBlocklistFetcher
    {
        private readonly int _timeoutMs;

        internal HttpBlocklistFetcher(int timeoutMs)
        {
            _timeoutMs = timeoutMs > 0 ? timeoutMs : 25000;
        }

        public long Download(string url, Stream destination, long maxBytes)
        {
            if (string.IsNullOrEmpty(url))
                throw new ArgumentException("Liste kaynağı adresi boş.");

            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri) ||
                !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Yalnızca güvenli HTTPS liste kaynakları kabul edilir.");
            }

            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var req = (HttpWebRequest)WebRequest.Create(uri);
            req.Method = "GET";
            req.UserAgent = "EtoDPX-Next/2.0";
            req.Timeout = _timeoutMs;
            req.ReadWriteTimeout = _timeoutMs;
            req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            req.AllowAutoRedirect = true;
            req.MaximumAutomaticRedirections = 3;

            using (var resp = (HttpWebResponse)req.GetResponse())
            {
                if (resp.StatusCode != HttpStatusCode.OK)
                    throw new IOException("Liste sunucusu HTTP " + (int)resp.StatusCode + " döndürdü.");

                string contentType = resp.ContentType ?? string.Empty;
                if (contentType.IndexOf("text/html", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    contentType.IndexOf("application/xhtml", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    contentType.IndexOf("application/json", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    throw new InvalidDataException(
                        "İndirilen yanıt düz metin listesi değil (" + contentType + "); ağ giriş ekranı (Captive Portal) engellendi.");
                }

                // Sikistirilmamis yanitlarda Content-Length kontrolu ile yarim kalan indirmeleri yakala.
                bool rawLengthKnown = resp.ContentLength > 0 &&
                    string.IsNullOrEmpty(resp.ContentEncoding);
                if (rawLengthKnown && resp.ContentLength > maxBytes)
                    throw new InvalidDataException("Uzak liste boyutu üst sınırı aşıyor.");

                using (Stream src = resp.GetResponseStream())
                {
                    if (src == null) throw new IOException("Liste yanıt akışı alınamadı.");
                    byte[] buffer = new byte[16384];
                    long total = 0;
                    int read;
                    while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        total += read;
                        if (total > maxBytes)
                            throw new InvalidDataException("İndirilen liste 64 MB sınırını aştı.");
                        destination.Write(buffer, 0, read);
                    }

                    if (rawLengthKnown && total != resp.ContentLength)
                        throw new IOException("İndirme eksik kaldı (" + total + "/" + resp.ContentLength + " bayt).");

                    return rawLengthKnown ? resp.ContentLength : -1L;
                }
            }
        }
    }

    internal sealed class BlocklistSettings
    {
        // HaGeZi DNS Blocklists kademeleri (GPL-3.0).
        // MIT depoya gomulmez; yalnizca kullanici --guncelle calistirdiginda indirilir.
        internal const string LightPrimaryUrl =
            "https://raw.githubusercontent.com/hagezi/dns-blocklists/main/wildcard/light-onlydomains.txt";
        internal const string LightFallbackUrl =
            "https://cdn.jsdelivr.net/gh/hagezi/dns-blocklists@latest/wildcard/light-onlydomains.txt";

        internal const string ProPrimaryUrl =
            "https://raw.githubusercontent.com/hagezi/dns-blocklists/main/wildcard/pro-onlydomains.txt";
        internal const string ProFallbackUrl =
            "https://cdn.jsdelivr.net/gh/hagezi/dns-blocklists@latest/wildcard/pro-onlydomains.txt";

        internal const string UltimatePrimaryUrl =
            "https://raw.githubusercontent.com/hagezi/dns-blocklists/main/wildcard/ultimate-onlydomains.txt";
        internal const string UltimateFallbackUrl =
            "https://cdn.jsdelivr.net/gh/hagezi/dns-blocklists@latest/wildcard/ultimate-onlydomains.txt";

        // Varsayilan uzak guncelleme listesi: HaGeZi Multi PRO (~240k+ kok alan adi, GPL-3.0).
        internal const string DefaultPrimaryUrl = ProPrimaryUrl;
        internal const string DefaultFallbackUrl = ProFallbackUrl;
        internal const string DefaultLicenseInfo =
            "GPL-3.0 (https://github.com/hagezi/dns-blocklists/blob/main/LICENSE)";

        public string SourceUrl = DefaultPrimaryUrl;
        public string FallbackUrl = DefaultFallbackUrl;
        public bool AutoUpdate = false; // Varsayilan kapali: tamamen kullanici kontrolunde.
        public int UpdateIntervalHours = 24;
        public int MinRemoteRules = 1000;

        internal static bool TryResolveTierUrls(string tierOrUrl, out string primaryUrl, out string fallbackUrl)
        {
            primaryUrl = null;
            fallbackUrl = null;
            if (string.IsNullOrEmpty(tierOrUrl)) return false;

            string key = tierOrUrl.Trim().ToLowerInvariant();
            if (key == "light" || string.Equals(tierOrUrl.Trim(), LightPrimaryUrl, StringComparison.OrdinalIgnoreCase))
            {
                primaryUrl = LightPrimaryUrl;
                fallbackUrl = LightFallbackUrl;
                return true;
            }
            if (key == "pro" || string.Equals(tierOrUrl.Trim(), ProPrimaryUrl, StringComparison.OrdinalIgnoreCase))
            {
                primaryUrl = ProPrimaryUrl;
                fallbackUrl = ProFallbackUrl;
                return true;
            }
            if (key == "ultimate" || string.Equals(tierOrUrl.Trim(), UltimatePrimaryUrl, StringComparison.OrdinalIgnoreCase))
            {
                primaryUrl = UltimatePrimaryUrl;
                fallbackUrl = UltimateFallbackUrl;
                return true;
            }
            return false;
        }

        internal static BlocklistSettings Load(string path)
        {
            var s = new BlocklistSettings();
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return s;

            try
            {
                foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string v = line.Substring(eq + 1).Trim();

                    if (k == "source_url" && v.Length > 0)
                    {
                        string tierPrimary, tierFallback;
                        if (TryResolveTierUrls(v, out tierPrimary, out tierFallback))
                        {
                            s.SourceUrl = tierPrimary;
                            s.FallbackUrl = tierFallback;
                        }
                        else
                        {
                            s.SourceUrl = v;
                            s.FallbackUrl = string.Empty;
                        }
                    }
                    else if (k == "fallback_url")
                    {
                        s.FallbackUrl = v;
                    }
                    else if (k == "auto_update")
                    {
                        string b = v.ToLowerInvariant();
                        if (b == "1" || b == "true" || b == "on" || b == "evet") s.AutoUpdate = true;
                        else if (b == "0" || b == "false" || b == "off" || b == "hayir") s.AutoUpdate = false;
                    }
                    else if (k == "update_interval_hours")
                    {
                        int h;
                        if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out h))
                            s.UpdateIntervalHours = Math.Max(1, Math.Min(720, h));
                    }
                    else if (k == "min_remote_rules")
                    {
                        int m;
                        if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out m))
                            s.MinRemoteRules = Math.Max(1, Math.Min(500000, m));
                    }
                }
            }
            catch { }
            return s;
        }
    }

    internal sealed class BlocklistMetadata
    {
        public string SourceUrl = string.Empty;
        public string SourceTitle = string.Empty;
        public string SourceVersion = string.Empty;
        public string SourceLicense = string.Empty;
        public DateTime UpdatedUtc = DateTime.MinValue;
        public string Sha256 = string.Empty;
        public int BlockCount;
        public int AllowCount;

        internal void SaveAtomic(string path)
        {
            string tmp = path + ".tmp." + Guid.NewGuid().ToString("N");
            var lines = new[]
            {
                "# EtoDPX Next reklam listesi kayit bilgisi",
                "source_url=" + (SourceUrl ?? string.Empty),
                "source_title=" + (SourceTitle ?? string.Empty),
                "source_version=" + (SourceVersion ?? string.Empty),
                "source_license=" + (SourceLicense ?? string.Empty),
                "updated_utc=" + UpdatedUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                "sha256=" + (Sha256 ?? string.Empty),
                "block_count=" + BlockCount.ToString(CultureInfo.InvariantCulture),
                "allow_count=" + AllowCount.ToString(CultureInfo.InvariantCulture)
            };
            try
            {
                File.WriteAllLines(tmp, lines, new UTF8Encoding(false));
                BlocklistManager.AtomicMoveOrReplace(tmp, path, null);
            }
            finally
            {
                if (File.Exists(tmp)) { try { File.Delete(tmp); } catch { } }
            }
        }

        internal static BlocklistMetadata Load(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            try
            {
                var m = new BlocklistMetadata();
                foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
                {
                    int eq = raw.IndexOf('=');
                    if (eq <= 0 || raw[0] == '#') continue;
                    string k = raw.Substring(0, eq).Trim();
                    string v = raw.Substring(eq + 1).Trim();
                    if (k == "source_url") m.SourceUrl = v;
                    else if (k == "source_title") m.SourceTitle = v;
                    else if (k == "source_version") m.SourceVersion = v;
                    else if (k == "source_license") m.SourceLicense = v;
                    else if (k == "sha256") m.Sha256 = v;
                    else if (k == "block_count") int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out m.BlockCount);
                    else if (k == "allow_count") int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out m.AllowCount);
                    else if (k == "updated_utc")
                    {
                        DateTime dt;
                        if (DateTime.TryParse(v, CultureInfo.InvariantCulture,
                            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out dt))
                            m.UpdatedUtc = dt;
                    }
                }
                return m;
            }
            catch { return null; }
        }
    }

    internal sealed class BlocklistUpdateResult
    {
        public DomainRules Rules;
        public BlocklistMetadata Metadata;
        public bool UsedFallbackMirror;
    }

    internal sealed class BlocklistManager
    {
        private readonly string _dir;
        private readonly IBlocklistFetcher _fetcher;
        private readonly object _updateLock = new object();

        internal string BlocklistPath { get { return Path.Combine(_dir, "adblock.txt"); } }
        internal string LastGoodPath { get { return Path.Combine(_dir, "adblock.lastgood.txt"); } }
        internal string AllowlistPath { get { return Path.Combine(_dir, "allowlist.txt"); } }
        internal string MetadataPath { get { return Path.Combine(_dir, "adblock-meta.conf"); } }
        internal string SettingsPath { get { return Path.Combine(_dir, "adblock.conf"); } }

        internal BlocklistManager(string directory)
            : this(directory, new HttpBlocklistFetcher(25000))
        {
        }

        internal BlocklistManager(string directory, IBlocklistFetcher fetcher)
        {
            if (string.IsNullOrEmpty(directory)) throw new ArgumentNullException("directory");
            if (fetcher == null) throw new ArgumentNullException("fetcher");
            _dir = directory;
            _fetcher = fetcher;
        }

        internal BlocklistSettings LoadSettings()
        {
            return BlocklistSettings.Load(SettingsPath);
        }

        internal BlocklistMetadata LoadMetadata()
        {
            return BlocklistMetadata.Load(MetadataPath);
        }

        internal void EnsureAllowlistFile()
        {
            if (File.Exists(AllowlistPath)) return;
            try
            {
                File.WriteAllText(AllowlistPath,
                    "# Kişisel izin listesi (güncellemelerde her zaman korunur).\r\n" +
                    "# Örnek: izinli.ornek.com\r\n",
                    new UTF8Encoding(false));
            }
            catch { }
        }

        // Mevcut listeyi yukler; ana liste bozulmussa son calisan yedege (adblock.lastgood.txt) geri doner.
        internal DomainRules LoadRules(out string recoveryNotice)
        {
            recoveryNotice = null;
            EnsureAllowlistFile();

            try
            {
                DomainRules primary = DomainRules.Load(BlocklistPath, AllowlistPath);
                return primary;
            }
            catch (Exception primaryEx)
            {
                if (!File.Exists(LastGoodPath))
                    throw;

                try
                {
                    DomainRules fallback = DomainRules.Load(LastGoodPath, AllowlistPath);
                    // Son calisan yedegi atomik olarak geri koy.
                    string restoreTmp = BlocklistPath + ".restore." + Guid.NewGuid().ToString("N");
                    try
                    {
                        File.Copy(LastGoodPath, restoreTmp, true);
                        AtomicMoveOrReplace(restoreTmp, BlocklistPath, null);
                    }
                    finally
                    {
                        if (File.Exists(restoreTmp)) { try { File.Delete(restoreTmp); } catch { } }
                    }
                    recoveryNotice = "Bozuk liste reddedildi; son çalışan liste geri yüklendi (" + primaryEx.Message + ").";
                    return fallback;
                }
                catch
                {
                    throw primaryEx;
                }
            }
        }

        internal bool IsAutoUpdateDue()
        {
            BlocklistSettings s = LoadSettings();
            if (!s.AutoUpdate) return false;
            BlocklistMetadata m = LoadMetadata();
            if (m == null || m.UpdatedUtc == DateTime.MinValue) return true;
            return (DateTime.UtcNow - m.UpdatedUtc).TotalHours >= s.UpdateIntervalHours;
        }

        internal BlocklistUpdateResult Update(string overrideTarget)
        {
            BlocklistSettings settings = LoadSettings();
            if (string.IsNullOrEmpty(overrideTarget) || overrideTarget.Trim().Length == 0)
            {
                return UpdateCore(settings.SourceUrl, settings.FallbackUrl, settings.MinRemoteRules);
            }

            string trimmed = overrideTarget.Trim();
            string tierPrimary, tierFallback;
            if (BlocklistSettings.TryResolveTierUrls(trimmed, out tierPrimary, out tierFallback))
            {
                return UpdateCore(tierPrimary, tierFallback, settings.MinRemoteRules);
            }

            Uri parsedUri;
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out parsedUri))
            {
                throw new ArgumentException(
                    "Geçersiz liste kademesi veya adresi. Geçerli seçenekler: light, pro, ultimate veya https://...");
            }

            return UpdateCore(trimmed, null, settings.MinRemoteRules);
        }

        internal BlocklistUpdateResult UpdateCore(string primaryUrl, string fallbackUrl, int minRemoteRules)
        {
            lock (_updateLock)
            {
                Directory.CreateDirectory(_dir);
                EnsureAllowlistFile();

                string stagingPath = BlocklistPath + ".tmp." + Guid.NewGuid().ToString("N");
                bool usedFallback = false;
                string activeUrl = primaryUrl;

                try
                {
                    try
                    {
                        DownloadToStaging(primaryUrl, stagingPath);
                    }
                    catch (Exception primaryErr)
                    {
                        if (string.IsNullOrEmpty(fallbackUrl)) throw;
                        if (File.Exists(stagingPath)) { try { File.Delete(stagingPath); } catch { } }
                        try
                        {
                            DownloadToStaging(fallbackUrl, stagingPath);
                            activeUrl = fallbackUrl;
                            usedFallback = true;
                        }
                        catch
                        {
                            throw primaryErr;
                        }
                    }

                    // 1. Ham dosya butunlugunu denetle (bos, ikili cop, HTML hata/giris sayfasi reddedilir).
                    ValidateRawTextFile(stagingPath);

                    // 2. Mevcut adblock.txt icine elle yazilmis !izinli satirlari varsa allowlist.txt'ye tasi ve koru.
                    PreserveInlineUserAllows();

                    // 3. Kisisel izin listesiyle birlestirerek tam ayristirma dogrulamasi yap.
                    DomainRules parsed = DomainRules.Load(stagingPath, AllowlistPath);
                    if (parsed.BlockCount < minRemoteRules)
                    {
                        throw new InvalidDataException(
                            "İndirilen liste beklenenden çok küçük (" + parsed.BlockCount +
                            " kural < " + minRemoteRules + "); eksik indirme reddedildi.");
                    }

                    // 4. Meta veri ve SHA-256 ozetini cikar.
                    string title, version, license;
                    ExtractHeaderMetadata(stagingPath, out title, out version, out license);
                    if (string.IsNullOrEmpty(license) &&
                        activeUrl.IndexOf("hagezi/dns-blocklists", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        license = BlocklistSettings.DefaultLicenseInfo;
                    }

                    var meta = new BlocklistMetadata
                    {
                        SourceUrl = activeUrl,
                        SourceTitle = title,
                        SourceVersion = version,
                        SourceLicense = license,
                        UpdatedUtc = DateTime.UtcNow,
                        Sha256 = ComputeSha256Hex(stagingPath),
                        BlockCount = parsed.BlockCount,
                        AllowCount = parsed.AllowCount
                    };

                    // 5. Son gecerli adblock.txt dosyasini adblock.lastgood.txt olarak koru ve atomik degistir.
                    if (File.Exists(BlocklistPath))
                    {
                        try
                        {
                            // Mevcut dosya gecerliyse lastgood olarak yedekle; bozuksa eski lastgood'u ezme!
                            DomainRules.Load(BlocklistPath, AllowlistPath);
                            AtomicMoveOrReplace(stagingPath, BlocklistPath, LastGoodPath);
                        }
                        catch
                        {
                            AtomicMoveOrReplace(stagingPath, BlocklistPath, null);
                        }
                    }
                    else
                    {
                        AtomicMoveOrReplace(stagingPath, BlocklistPath, null);
                    }

                    // Eger henuz lastgood yoksa yeni dogrulanmis listeyi lastgood olarak kopyala.
                    if (!File.Exists(LastGoodPath) && File.Exists(BlocklistPath))
                    {
                        try { File.Copy(BlocklistPath, LastGoodPath, false); } catch { }
                    }

                    meta.SaveAtomic(MetadataPath);

                    return new BlocklistUpdateResult
                    {
                        Rules = parsed,
                        Metadata = meta,
                        UsedFallbackMirror = usedFallback
                    };
                }
                finally
                {
                    if (File.Exists(stagingPath))
                    {
                        try { File.Delete(stagingPath); } catch { }
                    }
                }
            }
        }

        private void DownloadToStaging(string url, string stagingPath)
        {
            using (var fs = new FileStream(stagingPath, FileMode.Create, FileAccess.Write, FileShare.None, 16384))
            {
                _fetcher.Download(url, fs, DomainRules.MaxFileBytes);
                fs.Flush(true);
            }
        }

        private static void ValidateRawTextFile(string path)
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < 10)
                throw new InvalidDataException("İndirilen liste boş veya kesik.");
            if (info.Length > DomainRules.MaxFileBytes)
                throw new InvalidDataException("İndirilen liste 64 MB sınırını aşıyor.");

            byte[] sample = new byte[(int)Math.Min(4096L, info.Length)];
            int read;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                read = fs.Read(sample, 0, sample.Length);
            }
            for (int i = 0; i < read; i++)
            {
                if (sample[i] == 0)
                    throw new InvalidDataException("İndirilen dosya geçerli bir metin listesi değil (ikili veri).");
            }

            string head = Encoding.UTF8.GetString(sample, 0, read).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
            if (head.Length == 0 ||
                head[0] == '<' ||
                head[0] == '{' ||
                head[0] == '[' ||
                head.IndexOf("<!doctype", StringComparison.OrdinalIgnoreCase) >= 0 ||
                head.IndexOf("<html", StringComparison.OrdinalIgnoreCase) >= 0 ||
                head.IndexOf("<script", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                throw new InvalidDataException("İndirilen yanıt liste yerine HTML/XML/JSON sayfası içeriyor.");
            }
        }

        private void PreserveInlineUserAllows()
        {
            if (!File.Exists(BlocklistPath)) return;

            var existingAllows = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(AllowlistPath))
            {
                foreach (string raw in File.ReadAllLines(AllowlistPath, Encoding.UTF8))
                {
                    string s = raw.Split('#')[0].Trim();
                    if (s.StartsWith("!", StringComparison.Ordinal)) s = s.Substring(1).Trim();
                    string norm;
                    if (DomainRules.TryNormalizeDomain(s, out norm))
                        existingAllows.Add(norm);
                }
            }

            var toAppend = new List<string>();
            foreach (string raw in File.ReadAllLines(BlocklistPath, Encoding.UTF8))
            {
                string s = raw.Split('#')[0].Trim();
                if (s.Length <= 1 || s[0] != '!') continue;
                if (char.IsWhiteSpace(s[1]) || s[1] == '!' || s[1] == '-' || s[1] == '[' || s.IndexOf(':') >= 0)
                    continue;

                string norm;
                if (DomainRules.TryNormalizeDomain(s.Substring(1), out norm) && existingAllows.Add(norm))
                    toAppend.Add(norm);
            }

            if (toAppend.Count > 0)
            {
                var sb = new StringBuilder();
                foreach (string item in toAppend)
                    sb.AppendLine(item);
                File.AppendAllText(AllowlistPath, sb.ToString(), new UTF8Encoding(false));
            }
        }

        private static void ExtractHeaderMetadata(string path, out string title, out string version, out string license)
        {
            title = string.Empty;
            version = string.Empty;
            license = string.Empty;

            int lineCount = 0;
            foreach (string raw in File.ReadLines(path, Encoding.UTF8))
            {
                if (++lineCount > 60) break;
                string line = raw.Trim();
                if (line.Length == 0) continue;
                if (line[0] != '#' && line[0] != '!' && line[0] != ';') break;

                string body = line.TrimStart('#', '!', ';', ' ', '\t');
                if (body.StartsWith("Title:", StringComparison.OrdinalIgnoreCase) && title.Length == 0)
                    title = body.Substring(6).Trim();
                else if (body.StartsWith("Version:", StringComparison.OrdinalIgnoreCase) && version.Length == 0)
                    version = body.Substring(8).Trim();
                else if (body.StartsWith("License:", StringComparison.OrdinalIgnoreCase) && license.Length == 0)
                    license = body.Substring(8).Trim();
            }
        }

        private static string ComputeSha256Hex(string path)
        {
            using (SHA256 sha = SHA256.Create())
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 16384))
            {
                byte[] hash = sha.ComputeHash(fs);
                var sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                    sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }

        internal static void AtomicMoveOrReplace(string sourceTmp, string destination, string backupDestination)
        {
            if (File.Exists(destination))
            {
                try
                {
                    File.Replace(sourceTmp, destination, backupDestination, true);
                    return;
                }
                catch (PlatformNotSupportedException) { }
                catch (IOException)
                {
                    // Farkli birim veya gecici kilit durumunda yedekleyip tasi.
                }

                if (!string.IsNullOrEmpty(backupDestination))
                    File.Copy(destination, backupDestination, true);
                File.Copy(sourceTmp, destination, true);
                File.Delete(sourceTmp);
            }
            else
            {
                File.Move(sourceTmp, destination);
            }
        }
    }
}
