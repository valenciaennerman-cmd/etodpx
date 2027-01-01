using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Etodpx.AdBlock
{
    // Ayristirma sirasinda da 85.000 baytlik LOH esiginin altinda kalan (8192 x 8 = 64 KiB) parcali dizge listesi.
    // Boylece canli liste guncellemelerinde LOH parcalanmasi olusmaz ve bloklayici tam GC gerekmez.
    internal sealed class ChunkedStringList
    {
        private const int PageSize = 8192;
        private const int PageMask = PageSize - 1;

        private readonly List<string[]> _pages = new List<string[]>(4);
        private int _count;

        internal int Count { get { return _count; } }

        internal string this[int index]
        {
            get { return _pages[index >> 13][index & PageMask]; }
        }

        internal void Add(string item)
        {
            int pageIdx = _count >> 13;
            int slotIdx = _count & PageMask;
            if (pageIdx >= _pages.Count)
                _pages.Add(new string[PageSize]);
            _pages[pageIdx][slotIdx] = item;
            _count++;
        }
    }

    // 64 KiB parcali UTF-8/ASCII arena + acik adreslemeli int tablosu.
    // 85.000 baytlik LOH esiginin altinda kalir; sorgu yolunda sifir tahsis yapar.
    internal sealed class CompactDomainSet
    {
        private const int ChunkBytes = 65536;
        private const int BucketChunkInts = 16384; // 16384 * 4 = 65536 bayt (< LOH)
        private const int BucketChunkMask = BucketChunkInts - 1;

        internal static readonly CompactDomainSet Empty = new CompactDomainSet();

        private readonly byte[][] _arena;
        private readonly int[][] _buckets;
        private readonly int _bucketMask;
        private readonly int _count;

        private CompactDomainSet()
        {
            _arena = new byte[0][];
            _buckets = new int[0][];
            _bucketMask = 0;
            _count = 0;
        }

        internal CompactDomainSet(ChunkedStringList asciiLowerDomains, out int duplicateCount)
        {
            duplicateCount = 0;
            int n = asciiLowerDomains == null ? 0 : asciiLowerDomains.Count;
            if (n == 0)
            {
                _arena = new byte[0][];
                _buckets = new int[0][];
                _bucketMask = 0;
                _count = 0;
                return;
            }

            int cap = 16;
            long needed = (long)(n * 1.65) + 1;
            while (cap < needed)
            {
                if (cap >= (1 << 30)) throw new InvalidDataException("Kural tablosu kapasite sınırını aştı.");
                cap <<= 1;
            }

            _bucketMask = cap - 1;
            int bucketChunks = cap <= BucketChunkInts ? 1 : (cap >> 14);
            int firstChunkLen = cap <= BucketChunkInts ? cap : BucketChunkInts;
            _buckets = new int[bucketChunks][];
            for (int i = 0; i < bucketChunks; i++)
                _buckets[i] = new int[i == 0 ? firstChunkLen : BucketChunkInts];

            var chunks = new List<byte[]>((int)Math.Max(1L, ((long)n * 24L) / ChunkBytes + 1L));
            byte[] current = new byte[(int)Math.Min(ChunkBytes, Math.Max(512L, (long)n * 32L))];
            chunks.Add(current);
            int chunkIdx = 0;
            int offset = 0;
            int added = 0;
            int dups = 0;

            for (int i = 0; i < n; i++)
            {
                string domain = asciiLowerDomains[i];
                int len = domain.Length;
                if (len <= 0 || len > 253) continue;

                if (offset + 1 + len > current.Length)
                {
                    if (current.Length < ChunkBytes)
                    {
                        int nextSize = Math.Min(ChunkBytes, Math.Max(current.Length * 2, offset + 1 + len));
                        if (nextSize >= offset + 1 + len)
                        {
                            Array.Resize(ref current, nextSize);
                            chunks[chunkIdx] = current;
                        }
                        else
                        {
                            current = new byte[ChunkBytes];
                            chunks.Add(current);
                            chunkIdx++;
                            offset = 0;
                        }
                    }
                    else
                    {
                        current = new byte[ChunkBytes];
                        chunks.Add(current);
                        chunkIdx++;
                        offset = 0;
                    }
                }

                uint h = 2166136261u;
                current[offset] = (byte)len;
                int writePos = offset + 1;
                for (int j = 0; j < len; j++)
                {
                    byte b = (byte)domain[j];
                    current[writePos + j] = b;
                    h ^= b;
                    h *= 16777619u;
                }
                h = Mix(h);

                if (InsertOrExists(chunks, chunkIdx, offset, len, h))
                {
                    offset += 1 + len;
                    added++;
                }
                else
                {
                    dups++;
                }
            }

            _arena = chunks.ToArray();
            _count = added;
            duplicateCount = dups;
        }

        internal int Count { get { return _count; } }

        private bool InsertOrExists(List<byte[]> chunks, int chunkIdx, int offset, int len, uint hash)
        {
            byte[] candidateChunk = chunks[chunkIdx];
            int candidateStart = offset + 1;
            int slot = (int)hash & _bucketMask;
            while (true)
            {
                int[] bucketArr = _buckets[slot >> 14];
                int bucketIdx = slot & BucketChunkMask;
                int val = bucketArr[bucketIdx];
                if (val == 0)
                {
                    bucketArr[bucketIdx] = ((chunkIdx << 16) | offset) + 1;
                    return true;
                }

                int raw = val - 1;
                byte[] existingChunk = chunks[raw >> 16];
                int existingPos = raw & 0xFFFF;
                if (existingChunk[existingPos] == len &&
                    BytesEqual(existingChunk, existingPos + 1, candidateChunk, candidateStart, len))
                {
                    return false;
                }
                slot = (slot + 1) & _bucketMask;
            }
        }

        internal bool ContainsExact(byte[] asciiLower, int offset, int length)
        {
            if (_count == 0 || length <= 0 || length > 253) return false;
            uint h = Hash(asciiLower, offset, length);
            int slot = (int)h & _bucketMask;
            while (true)
            {
                int val = _buckets[slot >> 14][slot & BucketChunkMask];
                if (val == 0) return false;

                int raw = val - 1;
                byte[] chunk = _arena[raw >> 16];
                int pos = raw & 0xFFFF;
                if (chunk[pos] == length && BytesEqual(chunk, pos + 1, asciiLower, offset, length))
                    return true;

                slot = (slot + 1) & _bucketMask;
            }
        }

        internal bool MatchesSuffix(byte[] asciiLower, int offset, int length)
        {
            if (_count == 0 || length <= 0) return false;
            int end = offset + length;
            int cur = offset;
            while (cur < end)
            {
                if (ContainsExact(asciiLower, cur, end - cur)) return true;
                while (cur < end && asciiLower[cur] != (byte)'.') cur++;
                cur++;
            }
            return false;
        }

        internal bool MatchesSuffixString(string asciiLower, int startOffset)
        {
            if (_count == 0 || string.IsNullOrEmpty(asciiLower)) return false;
            int end = asciiLower.Length;
            int cur = startOffset;
            while (cur < end)
            {
                int len = end - cur;
                uint h = HashString(asciiLower, cur, len);
                int slot = (int)h & _bucketMask;
                while (true)
                {
                    int val = _buckets[slot >> 14][slot & BucketChunkMask];
                    if (val == 0) break;

                    int raw = val - 1;
                    byte[] chunk = _arena[raw >> 16];
                    int pos = raw & 0xFFFF;
                    if (chunk[pos] == len && StringEqualsBytes(asciiLower, cur, chunk, pos + 1, len))
                        return true;

                    slot = (slot + 1) & _bucketMask;
                }

                int dot = asciiLower.IndexOf('.', cur);
                if (dot < 0) break;
                cur = dot + 1;
            }
            return false;
        }

        internal void CopyUniqueTo(ChunkedStringList target)
        {
            for (int i = 0; i < _buckets.Length; i++)
            {
                int[] arr = _buckets[i];
                for (int j = 0; j < arr.Length; j++)
                {
                    int val = arr[j];
                    if (val == 0) continue;
                    int raw = val - 1;
                    byte[] chunk = _arena[raw >> 16];
                    int pos = raw & 0xFFFF;
                    int len = chunk[pos];
                    target.Add(Encoding.ASCII.GetString(chunk, pos + 1, len));
                }
            }
        }

        internal List<string> ToList()
        {
            var result = new List<string>(_count);
            for (int i = 0; i < _buckets.Length; i++)
            {
                int[] arr = _buckets[i];
                for (int j = 0; j < arr.Length; j++)
                {
                    int val = arr[j];
                    if (val == 0) continue;
                    int raw = val - 1;
                    byte[] chunk = _arena[raw >> 16];
                    int pos = raw & 0xFFFF;
                    int len = chunk[pos];
                    result.Add(Encoding.ASCII.GetString(chunk, pos + 1, len));
                }
            }
            result.Sort(StringComparer.Ordinal);
            return result;
        }

        private static uint Hash(byte[] buf, int offset, int len)
        {
            uint h = 2166136261u;
            int end = offset + len;
            for (int i = offset; i < end; i++)
            {
                h ^= buf[i];
                h *= 16777619u;
            }
            return Mix(h);
        }

        private static uint HashString(string s, int offset, int len)
        {
            uint h = 2166136261u;
            int end = offset + len;
            for (int i = offset; i < end; i++)
            {
                h ^= (byte)s[i];
                h *= 16777619u;
            }
            return Mix(h);
        }

        private static uint Mix(uint h)
        {
            h ^= h >> 16;
            h *= 0x85ebca6bu;
            h ^= h >> 13;
            h *= 0xc2b2ae35u;
            h ^= h >> 16;
            return h;
        }

        private static bool BytesEqual(byte[] a, int aPos, byte[] b, int bPos, int len)
        {
            for (int i = 0; i < len; i++)
                if (a[aPos + i] != b[bPos + i]) return false;
            return true;
        }

        private static bool StringEqualsBytes(string s, int sPos, byte[] b, int bPos, int len)
        {
            for (int i = 0; i < len; i++)
                if ((byte)s[sPos + i] != b[bPos + i]) return false;
            return true;
        }
    }

    internal sealed class DomainRules
    {
        internal const int DefaultMaxRules = 1000000;
        internal const long MaxFileBytes = 64L * 1024L * 1024L;

        private static readonly IdnMapping s_idn = new IdnMapping { UseStd3AsciiRules = false };

        private readonly CompactDomainSet _blocks;
        private readonly CompactDomainSet _exceptions;

        internal int BlockCount { get { return _blocks.Count; } }
        internal int AllowCount { get { return _exceptions.Count; } }
        internal int DuplicateCount { get; private set; }
        internal int InvalidCount { get; private set; }

        internal static DomainRules Load(string path)
        {
            return Load(path, null, DefaultMaxRules);
        }

        internal static DomainRules Load(string path, string allowlistPath)
        {
            return Load(path, allowlistPath, DefaultMaxRules);
        }

        // Canli guncelleme dahil hicbir zaman zorunlu bloklayici tam GC veya LOH sikistirmasi cagirmaz;
        // tum veriler 64 KiB parcalarda (< 85 KB LOH) tutuldugu icin aktif DNS sorgulari duraklatilmaz.
        internal static DomainRules Load(string path, string allowlistPath, int maxRules)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                throw new FileNotFoundException("Reklam engelleme listesi bulunamadı.", path);

            long len = new FileInfo(path).Length;
            if (len > MaxFileBytes)
                throw new InvalidDataException("Reklam listesi en fazla 64 MB olabilir.");

            IEnumerable<string> lines = File.ReadLines(path, Encoding.UTF8);
            if (!string.IsNullOrEmpty(allowlistPath) && File.Exists(allowlistPath))
            {
                long allowLen = new FileInfo(allowlistPath).Length;
                if (allowLen > MaxFileBytes)
                    throw new InvalidDataException("İzin listesi en fazla 64 MB olabilir.");
                lines = ConcatAllowlist(lines, File.ReadLines(allowlistPath, Encoding.UTF8));
            }
            return new DomainRules(lines, maxRules);
        }

        private static IEnumerable<string> ConcatAllowlist(IEnumerable<string> primary, IEnumerable<string> allowLines)
        {
            foreach (string line in primary) yield return line;
            foreach (string raw in allowLines)
            {
                if (raw == null) continue;
                string trimmed = raw.Trim();
                if (trimmed.Length == 0 || trimmed[0] == '#' || trimmed[0] == ';') continue;
                if (trimmed[0] == '!' || trimmed.StartsWith("@@||", StringComparison.Ordinal))
                    yield return trimmed;
                else
                    yield return "!" + trimmed;
            }
        }

        internal DomainRules(IEnumerable<string> lines)
            : this(lines, DefaultMaxRules)
        {
        }

        internal DomainRules(IEnumerable<string> lines, int maxRules)
        {
            if (lines == null) throw new ArgumentNullException("lines");
            if (maxRules <= 0) throw new ArgumentOutOfRangeException("maxRules");

            var rawBlocks = new ChunkedStringList();
            var rawAllows = new ChunkedStringList();
            int invalid = 0;
            bool first = true;

            // Asiri buyuk (orn. 10 milyon tekrarli satir) akislara karsi ham ust sinir korumasi.
            int hardRawLimit = maxRules <= (int.MaxValue / 4) ? maxRules * 4 : int.MaxValue;

            foreach (string rawLine in lines)
            {
                if (rawLine == null) continue;
                string line = rawLine;
                if (first && line.Length > 0 && line[0] == '\uFEFF')
                    line = line.Substring(1);
                first = false;

                bool isAllow;
                string normalized;
                ParseOutcome outcome = TryParseRuleLine(line, out normalized, out isAllow);
                if (outcome == ParseOutcome.Skip) continue;
                if (outcome == ParseOutcome.Invalid)
                {
                    invalid++;
                    continue;
                }

                if (isAllow) rawAllows.Add(normalized);
                else rawBlocks.Add(normalized);

                if (rawBlocks.Count + rawAllows.Count > hardRawLimit)
                    throw new InvalidDataException("Kural sayısı üst sınırı aşıldı (" + maxRules + ").");
            }

            InvalidCount = invalid;

            // 1. Izin kumesini kur (CompactDomainSet dogrudan tekillestirir).
            int allowDups = 0;
            CompactDomainSet prelimAllows = rawAllows.Count == 0
                ? CompactDomainSet.Empty
                : new CompactDomainSet(rawAllows, out allowDups);

            int blockDups = 0;
            CompactDomainSet dedupBlocks = rawBlocks.Count == 0
                ? CompactDomainSet.Empty
                : new CompactDomainSet(rawBlocks, out blockDups);

            DuplicateCount = allowDups + blockDups;
            if (dedupBlocks.Count + prelimAllows.Count > maxRules)
                throw new InvalidDataException("Kural sayısı üst sınırı aşıldı (" + maxRules + ").");

            rawBlocks = null;
            rawAllows = null;

            // 2. Alt izin kurallarini buda.
            var prunedAllowsList = new ChunkedStringList();
            if (prelimAllows.Count > 0)
            {
                var uniqueAllows = new ChunkedStringList();
                prelimAllows.CopyUniqueTo(uniqueAllows);
                for (int i = 0; i < uniqueAllows.Count; i++)
                {
                    string a = uniqueAllows[i];
                    int dot = a.IndexOf('.');
                    if (dot > 0 && prelimAllows.MatchesSuffixString(a, dot + 1)) continue;
                    prunedAllowsList.Add(a);
                }
            }

            int dummyDups;
            CompactDomainSet prelimPrunedAllows = prunedAllowsList.Count == 0
                ? CompactDomainSet.Empty
                : (prunedAllowsList.Count == prelimAllows.Count
                    ? prelimAllows
                    : new CompactDomainSet(prunedAllowsList, out dummyDups));

            // 3. Izin tarafindan kapsanan veya ust alan adi zaten engellenmis alt engel kurallarini buda.
            if (dedupBlocks.Count == 0)
            {
                throw new InvalidDataException("Etkin engel kuralı yok.");
            }

            var uniqueBlocks = new ChunkedStringList();
            dedupBlocks.CopyUniqueTo(uniqueBlocks);

            CompactDomainSet candidateSet = dedupBlocks;
            ChunkedStringList candidateList = uniqueBlocks;

            if (prelimPrunedAllows.Count > 0)
            {
                var filteredByAllow = new ChunkedStringList();
                for (int i = 0; i < uniqueBlocks.Count; i++)
                {
                    string b = uniqueBlocks[i];
                    if (!prelimPrunedAllows.MatchesSuffixString(b, 0))
                        filteredByAllow.Add(b);
                }
                if (filteredByAllow.Count != uniqueBlocks.Count)
                {
                    candidateList = filteredByAllow;
                    candidateSet = filteredByAllow.Count == 0
                        ? CompactDomainSet.Empty
                        : new CompactDomainSet(filteredByAllow, out dummyDups);
                }
            }

            ChunkedStringList finalBlocksList = null;
            for (int i = 0; i < candidateList.Count; i++)
            {
                string b = candidateList[i];
                int dot = b.IndexOf('.');
                if (dot > 0 && candidateSet.MatchesSuffixString(b, dot + 1))
                {
                    if (finalBlocksList == null)
                    {
                        finalBlocksList = new ChunkedStringList();
                        for (int k = 0; k < i; k++) finalBlocksList.Add(candidateList[k]);
                    }
                    continue;
                }
                if (finalBlocksList != null) finalBlocksList.Add(b);
            }

            if (finalBlocksList == null)
            {
                _blocks = candidateSet;
            }
            else
            {
                _blocks = finalBlocksList.Count == 0
                    ? CompactDomainSet.Empty
                    : new CompactDomainSet(finalBlocksList, out dummyDups);
            }

            if (_blocks.Count == 0)
                throw new InvalidDataException("Etkin engel kuralı yok.");

            // 4. Yalnizca aktif bir engel kuralinin alt dalini istisna yapan izinleri sakla.
            var finalAllowsList = new ChunkedStringList();
            for (int i = 0; i < prunedAllowsList.Count; i++)
            {
                string a = prunedAllowsList[i];
                if (_blocks.MatchesSuffixString(a, 0))
                    finalAllowsList.Add(a);
            }
            _exceptions = finalAllowsList.Count == 0
                ? CompactDomainSet.Empty
                : new CompactDomainSet(finalAllowsList, out dummyDups);
        }

        private enum ParseOutcome { Skip, Valid, Invalid }

        internal static bool TryNormalizeDomain(string raw, out string normalized)
        {
            normalized = null;
            if (string.IsNullOrEmpty(raw)) return false;

            string s = raw.Trim();
            if (s.Length == 0) return false;
            if (s[s.Length - 1] == '.')
            {
                s = s.Substring(0, s.Length - 1);
                if (s.Length == 0 || s[s.Length - 1] == '.') return false;
            }

            bool hasUnicode = false;
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] > 127) { hasUnicode = true; break; }
            }

            if (hasUnicode)
            {
                try { s = s_idn.GetAscii(s); }
                catch (ArgumentException) { return false; }
            }

            if (s.Length == 0 || s.Length > 253) return false;

            // Kucuk harfe cevir ve yapisal dogrula. Alt cizgi ('_') etiketlerde gecerlidir (_telemetry vb.).
            char[] buf = null;
            int labelStart = 0;
            int labelCount = 0;
            bool lastLabelHasLetter = false;

            for (int i = 0; i <= s.Length; i++)
            {
                if (i == s.Length || s[i] == '.')
                {
                    int labelLen = i - labelStart;
                    if (labelLen <= 0 || labelLen > 63) return false;
                    char firstChar = buf != null ? buf[labelStart] : s[labelStart];
                    char lastChar = buf != null ? buf[i - 1] : s[i - 1];
                    if (firstChar == '-' || lastChar == '-') return false;

                    if (labelLen >= 4)
                    {
                        char c0 = ToLowerAscii(s[labelStart]);
                        char c1 = ToLowerAscii(s[labelStart + 1]);
                        if (c0 == 'x' && c1 == 'n' && s[labelStart + 2] == '-' && s[labelStart + 3] == '-')
                        {
                            if (labelLen == 4) return false;
                            string punyLabel = buf != null
                                ? new string(buf, labelStart, labelLen)
                                : s.Substring(labelStart, labelLen).ToLowerInvariant();
                            try
                            {
                                string uni = s_idn.GetUnicode(punyLabel);
                                if (uni == punyLabel) return false;
                            }
                            catch (ArgumentException) { return false; }
                        }
                    }

                    labelCount++;
                    labelStart = i + 1;
                    if (i < s.Length) lastLabelHasLetter = false;
                    continue;
                }

                char c = s[i];
                if (c >= 'A' && c <= 'Z')
                {
                    if (buf == null)
                        buf = s.ToCharArray();
                    c = (char)(c + 32);
                    buf[i] = c;
                }

                bool isLower = c >= 'a' && c <= 'z';
                bool isDigit = c >= '0' && c <= '9';
                if (!isLower && !isDigit && c != '-' && c != '_') return false;
                if (isLower) lastLabelHasLetter = true;
            }

            // Tek etiketli TLD'ler ("com", "foo") ve harf icermeyen TLD'ler ("127.0.0.1", "a.__") reddedilir.
            if (labelCount < 2 || !lastLabelHasLetter) return false;

            normalized = buf != null ? new string(buf) : s;
            return true;
        }

        private static char ToLowerAscii(char c)
        {
            return (c >= 'A' && c <= 'Z') ? (char)(c + 32) : c;
        }

        private static ParseOutcome TryParseRuleLine(string rawLine, out string domain, out bool isAllow)
        {
            domain = null;
            isAllow = false;

            int hashIdx = rawLine.IndexOf('#');
            string s = (hashIdx >= 0 ? rawLine.Substring(0, hashIdx) : rawLine).Trim();
            if (s.Length == 0 || s[0] == ';') return ParseOutcome.Skip;

            if (s[0] == '!')
            {
                if (s.Length == 1 || char.IsWhiteSpace(s[1]) || s[1] == '!' || s[1] == '-' || s[1] == '[')
                    return ParseOutcome.Skip;
                if (s.IndexOf(':') >= 0 || s.IndexOf(' ') >= 0 || s.IndexOf('\t') >= 0)
                    return ParseOutcome.Skip;
                isAllow = true;
                return TryNormalizeDomain(s.Substring(1), out domain) ? ParseOutcome.Valid : ParseOutcome.Invalid;
            }

            if (s.StartsWith("@@||", StringComparison.Ordinal))
            {
                isAllow = true;
                return ParseAbpBody(s.Substring(4), out domain);
            }
            if (s.StartsWith("||", StringComparison.Ordinal))
            {
                isAllow = false;
                return ParseAbpBody(s.Substring(2), out domain);
            }

            int ws = IndexOfWhitespace(s);
            if (ws > 0)
            {
                string first = s.Substring(0, ws);
                if (first == "0.0.0.0" || first == "127.0.0.1" || first == "::1" || first == "::")
                {
                    string rest = s.Substring(ws + 1).Trim();
                    int ws2 = IndexOfWhitespace(rest);
                    string target = ws2 > 0 ? rest.Substring(0, ws2) : rest;
                    if (IsReservedHostsName(target)) return ParseOutcome.Skip;
                    return TryNormalizeDomain(target, out domain) ? ParseOutcome.Valid : ParseOutcome.Invalid;
                }
                return ParseOutcome.Invalid;
            }

            if (s.StartsWith("*.", StringComparison.Ordinal))
                s = s.Substring(2);
            else if (s.Length > 1 && s[0] == '.' && s[1] != '.')
                s = s.Substring(1);

            return TryNormalizeDomain(s, out domain) ? ParseOutcome.Valid : ParseOutcome.Invalid;
        }

        private static ParseOutcome ParseAbpBody(string body, out string domain)
        {
            domain = null;
            int dollar = body.IndexOf('$');
            if (dollar >= 0)
            {
                string mods = body.Substring(dollar + 1).Trim().ToLowerInvariant();
                if (mods != "important") return ParseOutcome.Invalid;
                body = body.Substring(0, dollar);
            }
            if (body.EndsWith("^", StringComparison.Ordinal))
                body = body.Substring(0, body.Length - 1);
            if (body.IndexOf('/') >= 0 || body.IndexOf('*') >= 0 || body.IndexOf('^') >= 0)
                return ParseOutcome.Invalid;
            return TryNormalizeDomain(body, out domain) ? ParseOutcome.Valid : ParseOutcome.Invalid;
        }

        private static int IndexOfWhitespace(string s)
        {
            for (int i = 0; i < s.Length; i++)
                if (s[i] == ' ' || s[i] == '\t') return i;
            return -1;
        }

        private static bool IsReservedHostsName(string name)
        {
            if (string.IsNullOrEmpty(name)) return true;
            string lower = name.ToLowerInvariant();
            return lower == "localhost" || lower == "localhost.localdomain" || lower == "local" ||
                   lower == "broadcasthost" || lower == "0.0.0.0" || lower == "127.0.0.1" ||
                   lower == "::1" || lower.StartsWith("ip6-", StringComparison.Ordinal);
        }

        internal bool Blocks(string name)
        {
            string normalized;
            if (!TryNormalizeDomain(name, out normalized)) return false;
            return _blocks.MatchesSuffixString(normalized, 0) &&
                   !_exceptions.MatchesSuffixString(normalized, 0);
        }

        internal bool BlocksAsciiLower(byte[] asciiLower, int offset, int length)
        {
            return _blocks.MatchesSuffix(asciiLower, offset, length) &&
                   !_exceptions.MatchesSuffix(asciiLower, offset, length);
        }

        internal string Namespaces(bool allow)
        {
            CompactDomainSet set = allow ? _exceptions : _blocks;
            List<string> items = set.ToList();
            var result = new List<string>(items.Count * 2);
            for (int i = 0; i < items.Count; i++)
            {
                string name = items[i];
                result.Add(name);
                result.Add("." + name);
            }
            return string.Join(",", result.ToArray());
        }
    }
}
