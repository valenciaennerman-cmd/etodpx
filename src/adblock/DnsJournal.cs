using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace Etodpx.AdBlock
{
    internal enum DnsJournalState
    {
        Clean = 0,
        Applying = 1,
        Active = 2,
        Restoring = 3,
        Faulted = 4,
        RecoveredByGuardian = 5
    }

    internal sealed class DnsJournalEntry
    {
        public DnsJournalState State = DnsJournalState.Clean;
        public string OwnerId = DnsJournal.DefaultOwnerId;
        public int ProcessId;
        public DateTime StartedUtc = DateTime.UtcNow;
        public DateTime UpdatedUtc = DateTime.UtcNow;
        public string AssignedServers = string.Empty;
        public string OriginalAdapterDns = string.Empty;
        public string LastError = string.Empty;
    }

    // DNS degisikliklerinden ONCE diske atomik olarak yazilan islem kaydi ve yedek ozeti.
    // Cokme, zorla sonlandirma (taskkill /F), kapanis yarisi veya yarim kalan islem sonrasi
    // yalnizca EtoDPX'e ait degisikligin guvenle tespit edilip geri alinmasini saglar.
    internal sealed class DnsJournal
    {
        internal const string DefaultOwnerId = "etodpx-20c4feba-1e87-46d0-9474-970520ee7689";
        internal const string FileName = "etodpx-adblock-journal.conf";

        private readonly string _path;
        private readonly object _gate = new object();

        internal string FilePath { get { return _path; } }

        internal DnsJournal(string directory)
        {
            if (string.IsNullOrEmpty(directory)) throw new ArgumentNullException("directory");
            _path = Path.Combine(directory, FileName);
        }

        internal DnsJournalEntry Read()
        {
            lock (_gate)
            {
                if (!File.Exists(_path)) return null;
                try
                {
                    var e = new DnsJournalEntry();
                    foreach (string raw in File.ReadAllLines(_path, Encoding.UTF8))
                    {
                        string line = raw.Trim();
                        if (line.Length == 0 || line[0] == '#') continue;
                        int eq = line.IndexOf('=');
                        if (eq <= 0) continue;
                        string k = line.Substring(0, eq).Trim();
                        string v = line.Substring(eq + 1).Trim();

                        if (k == "state")
                        {
                            DnsJournalState st;
                            if (Enum.TryParse(v, true, out st)) e.State = st;
                        }
                        else if (k == "owner_id") e.OwnerId = v;
                        else if (k == "pid") int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out e.ProcessId);
                        else if (k == "assigned_servers") e.AssignedServers = v;
                        else if (k == "original_adapter_dns") e.OriginalAdapterDns = v;
                        else if (k == "last_error_b64") e.LastError = DecodeB64(v);
                        else if (k == "started_utc")
                        {
                            DateTime dt;
                            if (DateTime.TryParse(v, CultureInfo.InvariantCulture,
                                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out dt))
                                e.StartedUtc = dt;
                        }
                        else if (k == "updated_utc")
                        {
                            DateTime dt;
                            if (DateTime.TryParse(v, CultureInfo.InvariantCulture,
                                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out dt))
                                e.UpdatedUtc = dt;
                        }
                    }
                    return e;
                }
                catch
                {
                    return new DnsJournalEntry
                    {
                        State = DnsJournalState.Faulted,
                        LastError = "İşlem günlüğü okunamadı; güvenlik için DNS geri alma denetlenecek."
                    };
                }
            }
        }

        internal bool NeedsRecovery(out DnsJournalEntry entry)
        {
            entry = Read();
            return entry != null && entry.State != DnsJournalState.Clean;
        }

        internal DnsJournalEntry BeginApply(string[] assignedServers, string[] originalAdapterDns)
        {
            var entry = new DnsJournalEntry
            {
                State = DnsJournalState.Applying,
                OwnerId = DefaultOwnerId,
                ProcessId = SafeCurrentPid(),
                StartedUtc = DateTime.UtcNow,
                UpdatedUtc = DateTime.UtcNow,
                AssignedServers = assignedServers == null ? string.Empty : string.Join(",", assignedServers),
                OriginalAdapterDns = originalAdapterDns == null ? string.Empty : string.Join(",", originalAdapterDns),
                LastError = string.Empty
            };
            WriteAtomic(entry);
            return entry;
        }

        internal void MarkActive(DnsJournalEntry entry, string[] assignedServers)
        {
            if (entry == null) entry = new DnsJournalEntry { ProcessId = SafeCurrentPid() };
            entry.State = DnsJournalState.Active;
            entry.UpdatedUtc = DateTime.UtcNow;
            if (assignedServers != null)
                entry.AssignedServers = string.Join(",", assignedServers);
            entry.LastError = string.Empty;
            WriteAtomic(entry);
        }

        internal void BeginRestore(DnsJournalEntry entry)
        {
            if (entry == null) entry = Read() ?? new DnsJournalEntry { ProcessId = SafeCurrentPid() };
            entry.State = DnsJournalState.Restoring;
            entry.UpdatedUtc = DateTime.UtcNow;
            WriteAtomic(entry);
        }

        internal void MarkRecoveredByGuardian(DnsJournalEntry entry)
        {
            if (entry == null) entry = Read() ?? new DnsJournalEntry { ProcessId = SafeCurrentPid() };
            entry.State = DnsJournalState.RecoveredByGuardian;
            entry.UpdatedUtc = DateTime.UtcNow;
            entry.LastError = string.Empty;
            WriteAtomic(entry);
        }

        internal void MarkFault(DnsJournalEntry entry, string errorMessage)
        {
            if (entry == null) entry = Read() ?? new DnsJournalEntry { ProcessId = SafeCurrentPid() };
            entry.State = DnsJournalState.Faulted;
            entry.UpdatedUtc = DateTime.UtcNow;
            entry.LastError = errorMessage ?? string.Empty;
            WriteAtomic(entry);
        }

        internal void Clear()
        {
            lock (_gate)
            {
                if (File.Exists(_path))
                {
                    File.Delete(_path);
                }
            }
        }

        private void WriteAtomic(DnsJournalEntry e)
        {
            lock (_gate)
            {
                string dir = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                string tmp = _path + ".tmp." + Guid.NewGuid().ToString("N");
                var lines = new[]
                {
                    "# EtoDPX Next DNS guvenilirlik islem kaydi",
                    "version=2.1",
                    "state=" + e.State.ToString().ToLowerInvariant(),
                    "owner_id=" + (e.OwnerId ?? DefaultOwnerId),
                    "pid=" + e.ProcessId.ToString(CultureInfo.InvariantCulture),
                    "started_utc=" + e.StartedUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                    "updated_utc=" + e.UpdatedUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                    "assigned_servers=" + (e.AssignedServers ?? string.Empty),
                    "original_adapter_dns=" + (e.OriginalAdapterDns ?? string.Empty),
                    "last_error_b64=" + EncodeB64(e.LastError)
                };

                try
                {
                    using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                    using (var sw = new StreamWriter(fs, new UTF8Encoding(false)))
                    {
                        for (int i = 0; i < lines.Length; i++) sw.WriteLine(lines[i]);
                        sw.Flush();
                        fs.Flush(true);
                    }
                    BlocklistManager.AtomicMoveOrReplace(tmp, _path, null);
                }
                finally
                {
                    if (File.Exists(tmp)) { try { File.Delete(tmp); } catch { } }
                }
            }
        }

        private static int SafeCurrentPid()
        {
            try { return Process.GetCurrentProcess().Id; }
            catch { return 0; }
        }

        private static string EncodeB64(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        }

        private static string DecodeB64(string b64)
        {
            if (string.IsNullOrEmpty(b64)) return string.Empty;
            try { return Encoding.UTF8.GetString(Convert.FromBase64String(b64)); }
            catch { return string.Empty; }
        }
    }
}
