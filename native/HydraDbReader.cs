using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace HydraCloud
{
    public class HydraGameRecord
    {
        public string Key;
        public string Title;
        public string ObjectId;
        public string Shop;
        public string ExecutablePath;
        public bool Installed;
        public double PlayTimeMs;
        public string IconUrl;
        public string LibraryImageUrl;
        public string HeroUrl;
    }

    /// <summary>
    /// Zero-dependency read-only LevelDB (.ldb Snappy SSTable + .log WAL) reader
    /// for %APPDATA%\hydralauncher\hydra-db. Opens files with FileShare.ReadWrite
    /// so it never locks or interferes with running Hydra.exe.
    /// </summary>
    public static class HydraDbReader
    {
        private static byte[] ReadAllBytesShared(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var ms = new MemoryStream())
            {
                fs.CopyTo(ms);
                return ms.ToArray();
            }
        }

        private static bool ReadVarint(byte[] buf, int offset, int end, out long value, out int nextPos)
        {
            value = 0;
            nextPos = offset;
            int shift = 0;
            while (nextPos < end)
            {
                byte b = buf[nextPos++];
                value |= (long)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return true;
                shift += 7;
                if (shift > 63) return false;
            }
            return false;
        }

        private static byte[] SnappyUncompress(byte[] buf, int offset, int count)
        {
            int pos = offset;
            int end = offset + count;
            long uncompressedLen;
            if (!ReadVarint(buf, pos, end, out uncompressedLen, out pos)) return null;
            if (uncompressedLen <= 0 || uncompressedLen > 16 * 1024 * 1024) return null;

            byte[] output = new byte[uncompressedLen];
            int outPos = 0;

            while (pos < end && outPos < uncompressedLen)
            {
                byte tag = buf[pos++];
                int type = tag & 3;
                if (type == 0)
                {
                    int litLen = (tag >> 2) + 1;
                    if (litLen > 60)
                    {
                        int extra = litLen - 60;
                        if (pos + extra > end) return null;
                        litLen = 0;
                        for (int i = 0; i < extra; i++) litLen |= (buf[pos++] << (8 * i));
                        litLen += 1;
                    }
                    if (pos + litLen > end || outPos + litLen > uncompressedLen) return null;
                    Buffer.BlockCopy(buf, pos, output, outPos, litLen);
                    pos += litLen;
                    outPos += litLen;
                }
                else
                {
                    int copyLen;
                    int backOff;
                    if (type == 1)
                    {
                        if (pos >= end) return null;
                        copyLen = ((tag >> 2) & 7) + 4;
                        backOff = ((tag & 0xE0) << 3) | buf[pos++];
                    }
                    else if (type == 2)
                    {
                        if (pos + 2 > end) return null;
                        copyLen = (tag >> 2) + 1;
                        backOff = buf[pos] | (buf[pos + 1] << 8);
                        pos += 2;
                    }
                    else
                    {
                        if (pos + 4 > end) return null;
                        copyLen = (tag >> 2) + 1;
                        backOff = buf[pos] | (buf[pos + 1] << 8) | (buf[pos + 2] << 16) | (buf[pos + 3] << 24);
                        pos += 4;
                    }
                    if (backOff <= 0 || backOff > outPos || outPos + copyLen > uncompressedLen) return null;
                    for (int i = 0; i < copyLen; i++)
                    {
                        output[outPos] = output[outPos - backOff];
                        outPos++;
                    }
                }
            }
            return outPos == uncompressedLen ? output : null;
        }

        private static byte[] ReadBlock(byte[] fileBuf, long offset, long size)
        {
            if (offset < 0 || size <= 0 || offset + size >= fileBuf.Length) return null;
            byte compType = fileBuf[offset + size];
            if (compType == 0)
            {
                byte[] raw = new byte[size];
                Buffer.BlockCopy(fileBuf, (int)offset, raw, 0, (int)size);
                return raw;
            }
            if (compType == 1) return SnappyUncompress(fileBuf, (int)offset, (int)size);
            return null;
        }

        private static List<KeyValuePair<byte[], byte[]>> IterBlockEntries(byte[] block)
        {
            var list = new List<KeyValuePair<byte[], byte[]>>();
            if (block == null || block.Length < 4) return list;
            int numRestarts = BitConverter.ToInt32(block, block.Length - 4);
            int limit = block.Length - 4 - (numRestarts * 4);
            if (limit <= 0 || limit > block.Length) return list;

            int pos = 0;
            byte[] lastKey = new byte[0];

            while (pos < limit)
            {
                long shared, nonShared, valLen;
                if (!ReadVarint(block, pos, limit, out shared, out pos)) break;
                if (!ReadVarint(block, pos, limit, out nonShared, out pos)) break;
                if (!ReadVarint(block, pos, limit, out valLen, out pos)) break;
                if (shared < 0 || nonShared < 0 || valLen < 0) break;
                if (shared > lastKey.Length || pos + nonShared + valLen > limit) break;

                byte[] key = new byte[shared + nonShared];
                if (shared > 0) Buffer.BlockCopy(lastKey, 0, key, 0, (int)shared);
                if (nonShared > 0) Buffer.BlockCopy(block, pos, key, (int)shared, (int)nonShared);
                pos += (int)nonShared;

                byte[] val = new byte[valLen];
                if (valLen > 0) Buffer.BlockCopy(block, pos, val, 0, (int)valLen);
                pos += (int)valLen;

                lastKey = key;
                list.Add(new KeyValuePair<byte[], byte[]>(key, val));
            }
            return list;
        }

        private static void ApplyLdbFile(byte[] fileBuf, Dictionary<string, Tuple<long, bool, string>> kvMap)
        {
            if (fileBuf == null || fileBuf.Length < 48) return;
            int footerStart = fileBuf.Length - 48;
            long metaOff, metaSize, idxOff, idxSize;
            int p = footerStart;
            if (!ReadVarint(fileBuf, p, fileBuf.Length, out metaOff, out p)) return;
            if (!ReadVarint(fileBuf, p, fileBuf.Length, out metaSize, out p)) return;
            if (!ReadVarint(fileBuf, p, fileBuf.Length, out idxOff, out p)) return;
            if (!ReadVarint(fileBuf, p, fileBuf.Length, out idxSize, out p)) return;

            byte[] idxBlock = ReadBlock(fileBuf, idxOff, idxSize);
            foreach (var ie in IterBlockEntries(idxBlock))
            {
                long bOff, bSize;
                int vp = 0;
                if (!ReadVarint(ie.Value, vp, ie.Value.Length, out bOff, out vp)) continue;
                if (!ReadVarint(ie.Value, vp, ie.Value.Length, out bSize, out vp)) continue;

                byte[] dataBlock = ReadBlock(fileBuf, bOff, bSize);
                foreach (var kv in IterBlockEntries(dataBlock))
                {
                    if (kv.Key.Length < 8) continue;
                    string userKey = Encoding.UTF8.GetString(kv.Key, 0, kv.Key.Length - 8);
                    if (!userKey.StartsWith("!games!", StringComparison.Ordinal)) continue;

                    ulong tagAndSeq = BitConverter.ToUInt64(kv.Key, kv.Key.Length - 8);
                    byte valueType = (byte)(tagAndSeq & 0xFF);
                    long seq = (long)(tagAndSeq >> 8);
                    bool isDel = (valueType == 0);
                    string valStr = isDel ? null : Encoding.UTF8.GetString(kv.Value);

                    Tuple<long, bool, string> existing;
                    if (!kvMap.TryGetValue(userKey, out existing) || seq >= existing.Item1)
                        kvMap[userKey] = Tuple.Create(seq, isDel, valStr);
                }
            }
        }

        private static void ApplyLogFile(byte[] fileBuf, Dictionary<string, Tuple<long, bool, string>> kvMap)
        {
            if (fileBuf == null || fileBuf.Length < 7) return;
            const int BlockSize = 32768;
            var assembled = new MemoryStream();
            bool inFragment = false;

            for (int blockStart = 0; blockStart < fileBuf.Length; blockStart += BlockSize)
            {
                int blockEnd = Math.Min(blockStart + BlockSize, fileBuf.Length);
                int pos = blockStart;

                while (pos + 7 <= blockEnd)
                {
                    int len = fileBuf[pos + 4] | (fileBuf[pos + 5] << 8);
                    byte recType = fileBuf[pos + 6];
                    pos += 7;
                    if (recType == 0) break; // zero padding at end of block
                    if (pos + len > blockEnd) break;

                    if (recType == 1) // FULL
                    {
                        ApplyWriteBatch(fileBuf, pos, len, kvMap);
                        inFragment = false;
                    }
                    else if (recType == 2) // FIRST
                    {
                        assembled.SetLength(0);
                        assembled.Write(fileBuf, pos, len);
                        inFragment = true;
                    }
                    else if (recType == 3 && inFragment) // MIDDLE
                    {
                        assembled.Write(fileBuf, pos, len);
                    }
                    else if (recType == 4 && inFragment) // LAST
                    {
                        assembled.Write(fileBuf, pos, len);
                        byte[] batch = assembled.ToArray();
                        ApplyWriteBatch(batch, 0, batch.Length, kvMap);
                        inFragment = false;
                    }
                    pos += len;
                }
            }
        }

        private static void ApplyWriteBatch(byte[] buf, int offset, int len, Dictionary<string, Tuple<long, bool, string>> kvMap)
        {
            if (len < 12) return;
            long seq = BitConverter.ToInt64(buf, offset);
            int count = BitConverter.ToInt32(buf, offset + 8);
            int pos = offset + 12;
            int end = offset + len;

            for (int i = 0; i < count && pos < end; i++)
            {
                byte tag = buf[pos++];
                long keyLen;
                if (!ReadVarint(buf, pos, end, out keyLen, out pos)) break;
                if (keyLen < 0 || pos + keyLen > end) break;
                string key = Encoding.UTF8.GetString(buf, pos, (int)keyLen);
                pos += (int)keyLen;

                long curSeq = seq + i;
                if (tag == 1) // Put
                {
                    long valLen;
                    if (!ReadVarint(buf, pos, end, out valLen, out pos)) break;
                    if (valLen < 0 || pos + valLen > end) break;
                    if (key.StartsWith("!games!", StringComparison.Ordinal))
                    {
                        string val = Encoding.UTF8.GetString(buf, pos, (int)valLen);
                        Tuple<long, bool, string> existing;
                        if (!kvMap.TryGetValue(key, out existing) || curSeq >= existing.Item1)
                            kvMap[key] = Tuple.Create(curSeq, false, val);
                    }
                    pos += (int)valLen;
                }
                else if (tag == 0) // Delete
                {
                    if (key.StartsWith("!games!", StringComparison.Ordinal))
                    {
                        Tuple<long, bool, string> existing;
                        if (!kvMap.TryGetValue(key, out existing) || curSeq >= existing.Item1)
                            kvMap[key] = Tuple.Create(curSeq, true, (string)null);
                    }
                }
                else break;
            }
        }

        public static string ResolveActiveHydraDbDir()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string[] candidates = new string[]
            {
                Path.Combine(appData, "hydralauncher-native", "hydra-db"),
                Path.Combine(appData, "hydralauncher", "hydra-db")
            };

            string bestDir = null;
            DateTime bestTime = DateTime.MinValue;

            foreach (string dir in candidates)
            {
                if (!Directory.Exists(dir)) continue;
                DateTime latest = Directory.GetLastWriteTimeUtc(dir);
                try
                {
                    foreach (string f in Directory.GetFiles(dir))
                    {
                        string ext = Path.GetExtension(f);
                        if (ext.Equals(".ldb", StringComparison.OrdinalIgnoreCase) || ext.Equals(".log", StringComparison.OrdinalIgnoreCase))
                        {
                            DateTime ft = File.GetLastWriteTimeUtc(f);
                            if (ft > latest) latest = ft;
                        }
                    }
                }
                catch { }
                if (bestDir == null || latest > bestTime)
                {
                    bestDir = dir;
                    bestTime = latest;
                }
            }
            return bestDir;
        }

        public static DateTime GetHydraDbLastWriteUtc()
        {
            string dbDir = ResolveActiveHydraDbDir();
            if (string.IsNullOrEmpty(dbDir) || !Directory.Exists(dbDir)) return DateTime.MinValue;
            DateTime latest = Directory.GetLastWriteTimeUtc(dbDir);
            try
            {
                foreach (string f in Directory.GetFiles(dbDir))
                {
                    string ext = Path.GetExtension(f);
                    if (ext.Equals(".ldb", StringComparison.OrdinalIgnoreCase) || ext.Equals(".log", StringComparison.OrdinalIgnoreCase))
                    {
                        DateTime ft = File.GetLastWriteTimeUtc(f);
                        if (ft > latest) latest = ft;
                    }
                }
            }
            catch { }
            return latest;
        }

        public static List<HydraGameRecord> ReadHydraLibrary()
        {
            var result = new List<HydraGameRecord>();
            string dbDir = ResolveActiveHydraDbDir();
            if (string.IsNullOrEmpty(dbDir) || !Directory.Exists(dbDir)) return result;

            var kvMap = new Dictionary<string, Tuple<long, bool, string>>();
            try
            {
                var ldbFiles = Directory.GetFiles(dbDir, "*.ldb").OrderBy(delegate(string f) { return f; }).ToList();
                foreach (string f in ldbFiles)
                {
                    try { ApplyLdbFile(ReadAllBytesShared(f), kvMap); } catch { }
                }

                var logFiles = Directory.GetFiles(dbDir, "*.log").OrderBy(delegate(string f) { return f; }).ToList();
                foreach (string f in logFiles)
                {
                    try { ApplyLogFile(ReadAllBytesShared(f), kvMap); } catch { }
                }
            }
            catch { }

            var js = new JavaScriptSerializer();
            js.MaxJsonLength = 16 * 1024 * 1024;

            foreach (var kv in kvMap)
            {
                if (kv.Value.Item2 || string.IsNullOrEmpty(kv.Value.Item3)) continue;
                try
                {
                    var d = js.DeserializeObject(kv.Value.Item3) as Dictionary<string, object>;
                    if (d == null) continue;
                    object delObj;
                    if (d.TryGetValue("isDeleted", out delObj) && delObj is bool && (bool)delObj) continue;

                    string title = GetStr(d, "title");
                    if (string.IsNullOrWhiteSpace(title)) continue;

                    string exePath = GetStr(d, "executablePath");
                    bool installed = !string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath);

                    double playMs = 0;
                    object ptObj;
                    if (d.TryGetValue("playTimeInMilliseconds", out ptObj) && ptObj != null)
                        double.TryParse(ptObj.ToString(), out playMs);

                    result.Add(new HydraGameRecord
                    {
                        Key = kv.Key,
                        Title = title.Trim(),
                        ObjectId = GetStr(d, "objectId"),
                        Shop = GetStr(d, "shop"),
                        ExecutablePath = exePath,
                        Installed = installed,
                        PlayTimeMs = playMs,
                        IconUrl = GetStr(d, "iconUrl"),
                        LibraryImageUrl = GetStr(d, "libraryImageUrl"),
                        HeroUrl = GetStr(d, "libraryHeroImageUrl")
                    });
                }
                catch { }
            }
            return result;
        }

        private static string GetStr(Dictionary<string, object> d, string key)
        {
            object v;
            if (d.TryGetValue(key, out v) && v != null) return v.ToString();
            return null;
        }
    }
}
