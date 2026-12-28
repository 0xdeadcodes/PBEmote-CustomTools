using System.IO;
using System.Text;

namespace PBEmoteStudio.Core;

public sealed class PackFileEntry
{
    public string NodeName { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public uint Attr { get; set; }
    public uint Offset { get; set; }
    public uint Size { get; set; }
    public byte[] RawEntry { get; set; } = new byte[I3PackCodec.Pfn3EntrySize];
    public byte[] Data { get; set; } = Array.Empty<byte>();

    public bool IsEncrypted => I3PackCodec.IsPayloadEncrypted(Attr);
    public string SizeFormatted => Size >= 1024 * 1024 ? $"{Size / 1048576.0:F2} MB" : Size >= 1024 ? $"{Size / 1024.0:F1} KB" : $"{Size} B";
    public string ModeLabel => IsEncrypted ? $"ENC (0x{Attr:X8})" : "RAW";
}

public sealed class PackNode
{
    public uint TypeIdx { get; set; }
    public ulong ObjId { get; set; }
    public string Name { get; set; } = string.Empty;
    public bool IsPfn3 { get; set; }
    public byte[] PrefixBytes { get; set; } = Array.Empty<byte>();
    public ushort Pfn3Seed { get; set; } = 0x0200;
    public byte[] Pfn3Suffix { get; set; } = Array.Empty<byte>();
    public List<PackFileEntry> Files { get; set; } = new();
    public byte[] ExtraGap { get; set; } = Array.Empty<byte>();
}

public sealed class I3PackFile
{
    public string SourcePath { get; set; } = string.Empty;
    public byte[] Header { get; set; } = new byte[I3R2File.HeaderSize];
    public byte[] StrBlob { get; set; } = Array.Empty<byte>();
    public List<PackNode> Nodes { get; set; } = new();

    public IEnumerable<PackFileEntry> AllFiles => Nodes.SelectMany(n => n.Files);

    public (PackNode node, PackFileEntry entry)? FindFile(string name)
    {
        string key = name.Trim().Replace('\\', '/').ToLowerInvariant();
        string baseName = key.Contains('/') ? key[(key.LastIndexOf('/') + 1)..] : key;
        foreach (var n in Nodes)
        {
            foreach (var fe in n.Files)
            {
                string fl = fe.Name.ToLowerInvariant();
                if (key == fl || key == $"{n.Name.ToLowerInvariant()}/{fl}" || baseName == fl)
                    return (n, fe);
            }
        }
        return null;
    }
}

public sealed class RscSoundEntry
{
    public uint RType { get; set; } = 5;
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public uint Unk { get; set; }
    public float MinDist { get; set; } = 4.1f;
    public float MaxDistOrVol { get; set; } = 1.0f;
    public uint U1 { get; set; } = 50;
    public uint U2 { get; set; } = 70;
}

public sealed class PefEmoteEntry
{
    public ulong KeyId { get; set; }
    public string KeyName { get; set; } = string.Empty;
    public int ItemId { get; set; }
    public string LinkedToCharaAI { get; set; } = string.Empty;
    public float PlayTime { get; set; }
    public int PlayTimeFileOffset { get; set; }
    public int UIShapeIndex { get; set; }
    public int UITemplateIndex { get; set; }
}

public static class I3PackCodec
{
    public const int Pfn3EntrySize = 0x5C;
    public const uint Pfn3KeyTableVa = 0x01179708;
    public const int Pfn3KeyTableSize = 3 * 256 * 16; // 12,288 bytes
    private const uint AttrEncryptedFlag = 0x08000000;
    private const uint AttrEncryptedMask = 0x08010000;

    public static bool IsPayloadEncrypted(uint attr)
    {
        if ((attr & AttrEncryptedFlag) == 0) return false;
        ushort seed = (ushort)(attr & 0xFFFF);
        if (seed == 0) return true; // 2048B BitRotate(3)
        uint hi = (attr >> 8) & 0xFF;
        return (attr & AttrEncryptedMask) == AttrEncryptedMask && hi >= 1 && hi <= 3;
    }

    public static byte[] DecryptPayload(byte[] data, uint attr, byte[] kt)
    {
        if ((attr & AttrEncryptedFlag) == 0) return (byte[])data.Clone();
        ushort seed = (ushort)(attr & 0xFFFF);
        var result = new byte[data.Length];
        if (seed == 0)
        {
            const int chunkSz = 2048;
            for (int off = 0; off < data.Length; off += chunkSz)
            {
                int len = Math.Min(chunkSz, data.Length - off);
                byte[] dec = RorBuf(data[off..(off + len)], 3);
                Buffer.BlockCopy(dec, 0, result, off, len);
            }
            return result;
        }
        else
        {
            const int chunkSz = 0x10000;
            for (int off = 0; off < data.Length; off += chunkSz)
            {
                int len = Math.Min(chunkSz, data.Length - off);
                byte[] dec = Pfn3Decrypt(data[off..(off + len)], seed, kt);
                Buffer.BlockCopy(dec, 0, result, off, len);
            }
            return result;
        }
    }

    public static byte[] EncryptPayload(byte[] data, uint attr, byte[] kt)
    {
        if ((attr & AttrEncryptedFlag) == 0) return (byte[])data.Clone();
        ushort seed = (ushort)(attr & 0xFFFF);
        var result = new byte[data.Length];
        if (seed == 0)
        {
            const int chunkSz = 2048;
            for (int off = 0; off < data.Length; off += chunkSz)
            {
                int len = Math.Min(chunkSz, data.Length - off);
                byte[] enc = RolBuf(data[off..(off + len)], 3);
                Buffer.BlockCopy(enc, 0, result, off, len);
            }
            return result;
        }
        else
        {
            const int chunkSz = 0x10000;
            for (int off = 0; off < data.Length; off += chunkSz)
            {
                int len = Math.Min(chunkSz, data.Length - off);
                byte[] enc = Pfn3Encrypt(data[off..(off + len)], seed, kt);
                Buffer.BlockCopy(enc, 0, result, off, len);
            }
            return result;
        }
    }

    public static byte[] LoadKeyTable(string gameDir, string? cachePath = null)
    {
        if (!string.IsNullOrEmpty(cachePath) && File.Exists(cachePath))
        {
            byte[] cached = File.ReadAllBytes(cachePath);
            if (cached.Length == Pfn3KeyTableSize) return cached;
        }

        string[] candidates =
        {
            Path.Combine(gameDir, "PointBlank_NoVMP.exe"),
            Path.Combine(gameDir, "_work", "emote_phase2", "pfn3_keytable.bin")
        };

        foreach (string c in candidates)
        {
            if (!File.Exists(c)) continue;
            if (c.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
            {
                byte[] kt = File.ReadAllBytes(c);
                if (kt.Length == Pfn3KeyTableSize) return kt;
            }
            else
            {
                byte[] eb = File.ReadAllBytes(c);
                int pe = BitConverter.ToInt32(eb, 0x3C);
                ushort ns = BitConverter.ToUInt16(eb, pe + 6);
                ushort osz = BitConverter.ToUInt16(eb, pe + 20);
                uint ib = BitConverter.ToUInt32(eb, pe + 52);
                uint trva = Pfn3KeyTableVa - ib;
                for (int i = 0; i < ns; i++)
                {
                    int so = pe + 24 + osz + i * 40;
                    uint vsz = BitConverter.ToUInt32(eb, so + 8);
                    uint rva = BitConverter.ToUInt32(eb, so + 12);
                    uint rsz = BitConverter.ToUInt32(eb, so + 16);
                    uint raw = BitConverter.ToUInt32(eb, so + 20);
                    if (trva >= rva && trva < rva + Math.Max(vsz, rsz))
                    {
                        int off = (int)(raw + (trva - rva));
                        byte[] kt = eb[off..(off + Pfn3KeyTableSize)];
                        if (!string.IsNullOrEmpty(cachePath))
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(cachePath))!);
                            File.WriteAllBytes(cachePath, kt);
                        }
                        return kt;
                    }
                }
            }
        }
        throw new FileNotFoundException("Could not load 12,288-byte PFN3 key table from PointBlank_NoVMP.exe or pfn3_keytable.bin.");
    }

    public static byte[] RolBuf(byte[] buf, int bits)
    {
        int n = buf.Length;
        if (n == 0) return Array.Empty<byte>();
        int r = 8 - bits;
        var dst = new byte[n];
        for (int i = 0; i < n; i++)
            dst[i] = (byte)(((buf[i] << bits) | (buf[(i + 1) % n] >> r)) & 0xFF);
        return dst;
    }

    public static byte[] RorBuf(byte[] buf, int bits)
    {
        int n = buf.Length;
        if (n == 0) return Array.Empty<byte>();
        int r = 8 - bits;
        var dst = new byte[n];
        for (int i = 0; i < n; i++)
            dst[i] = (byte)(((buf[i] >> bits) | (buf[i == 0 ? n - 1 : i - 1] << r)) & 0xFF);
        return dst;
    }

    private static ReadOnlySpan<byte> GetKey(byte[] kt, ushort seed)
    {
        int hi = (seed >> 8) & 0xFF;
        int lo = seed & 0xFF;
        if (hi < 1 || hi > 3) throw new ArgumentOutOfRangeException(nameof(seed), $"Invalid PFN3 seed 0x{seed:X4}");
        int idx = ((hi - 1) << 8) + lo;
        return kt.AsSpan(idx * 16, 16);
    }

    public static byte[] Pfn3Encrypt(byte[] buf, ushort seed, byte[] kt)
    {
        var key = GetKey(kt, seed);
        int n = buf.Length;
        int L = n & 0xFF;
        var dst = new byte[n];
        for (int i = 0; i < n; i++)
        {
            int b = i & 0xFF;
            int k = key[i & 15];
            int a = buf[i] ^ ((i + 1) & 0xFF);
            int c = (i & 15) switch
            {
                0 => (a + k) & 0xFF,
                1 => (a + k + b) & 0xFF,
                2 => (a + k - b) & 0xFF,
                3 => (a + k - b + L) & 0xFF,
                4 => (a + k - L + b) & 0xFF,
                5 => (a + k + L) & 0xFF,
                6 => (a + k - L) & 0xFF,
                7 => ((a + k) & 0xFF) ^ L,
                8 => ((a + k) & 0xFF) ^ b,
                9 => ((a + k) & 0xFF) ^ ((L - b) & 0xFF),
                10 => (a + (b ^ L) + k) & 0xFF,
                11 => (a - (b ^ L) + k) & 0xFF,
                12 => (((a + k) & 0xFF) ^ b) ^ L,
                13 => (a + k + b + L) & 0xFF,
                14 => (a + k - b - L) & 0xFF,
                _ => ((a + k) & 0xFF) ^ ((b + L) & 0xFF)
            };
            dst[i] = (byte)c;
        }
        return dst;
    }

    public static byte[] Pfn3Decrypt(byte[] buf, ushort seed, byte[] kt)
    {
        var key = GetKey(kt, seed);
        int n = buf.Length;
        int L = n & 0xFF;
        var dst = new byte[n];
        for (int i = 0; i < n; i++)
        {
            int c = buf[i];
            int b = i & 0xFF;
            int k = key[i & 15];
            int x = (i & 15) switch
            {
                0 => (c - k) & 0xFF,
                1 => (c - b - k) & 0xFF,
                2 => (c + b - k) & 0xFF,
                3 => (c - L + b - k) & 0xFF,
                4 => (c - b + L - k) & 0xFF,
                5 => (c - L - k) & 0xFF,
                6 => (c + L - k) & 0xFF,
                7 => ((c ^ L) - k) & 0xFF,
                8 => ((c ^ b) - k) & 0xFF,
                9 => ((c ^ ((L - b) & 0xFF)) - k) & 0xFF,
                10 => (c - k - (b ^ L)) & 0xFF,
                11 => (c - k + (b ^ L)) & 0xFF,
                12 => (((c ^ L) ^ b) - k) & 0xFF,
                13 => (c - L - b - k) & 0xFF,
                14 => (c + L + b - k) & 0xFF,
                _ => ((c ^ ((b + L) & 0xFF)) - k) & 0xFF
            };
            dst[i] = (byte)(x ^ ((i + 1) & 0xFF));
        }
        return dst;
    }

    public static I3PackFile ReadPack(string path, byte[] kt)
    {
        var pack = ReadPackBytes(File.ReadAllBytes(path), kt);
        pack.SourcePath = path;
        return pack;
    }

    public static I3PackFile ReadPackBytes(byte[] data, byte[] kt)
    {
        if (data.Length < I3R2File.HeaderSize || Encoding.ASCII.GetString(data, 0, 4) != "I3R2")
            throw new InvalidDataException("Not a valid I3R2 .i3Pack");

        ulong strOff = BitConverter.ToUInt64(data, 0x10);
        ulong strSz = BitConverter.ToUInt64(data, 0x18);
        uint objCnt = BitConverter.ToUInt32(data, 0x20);
        ulong objOff = BitConverter.ToUInt64(data, 0x24);

        var pack = new I3PackFile
        {
            Header = data[..I3R2File.HeaderSize],
            StrBlob = data[(int)strOff..(int)(strOff + strSz)]
        };

        var rawObjs = new (uint tidx, ulong oid, ulong off, ulong sz)[objCnt];
        for (int i = 0; i < objCnt; i++)
        {
            int eo = (int)objOff + i * I3R2File.ObjEntrySize;
            rawObjs[i] = (
                BitConverter.ToUInt32(data, eo),
                BitConverter.ToUInt64(data, eo + 4),
                BitConverter.ToUInt64(data, eo + 12),
                BitConverter.ToUInt64(data, eo + 20)
            );
        }

        for (int i = 0; i < objCnt; i++)
        {
            var (tidx, oid, off, sz) = rawObjs[i];
            byte[] blob = data[(int)off..(int)(off + sz)];
            int nlen = blob.Length > 0 ? blob[0] : 0;
            string nname = blob.Length > nlen ? Encoding.ASCII.GetString(blob, 1, nlen) : "";
            int tpos = I3ChrCodec.FindAscii(blob, "TRN3");
            int pfnPos = tpos >= 0 ? tpos + 0x4C : -1;

            var node = new PackNode
            {
                TypeIdx = tidx,
                ObjId = oid,
                Name = nname,
                PrefixBytes = blob
            };

            if (pfnPos >= 0 && pfnPos + 10 <= blob.Length)
            {
                byte[] hdr8 = RorBuf(blob[pfnPos..(pfnPos + 8)], 3);
                if (Encoding.ASCII.GetString(hdr8, 0, 4) == "PFN3")
                {
                    uint fcnt = BitConverter.ToUInt32(hdr8, 4);
                    ushort seed = BitConverter.ToUInt16(blob, pfnPos + 8);
                    node.IsPfn3 = true;
                    node.Pfn3Seed = seed;
                    node.PrefixBytes = blob[..pfnPos];
                    int cur = pfnPos + 10;
                    for (int j = 0; j < fcnt; j++, cur += Pfn3EntrySize)
                    {
                        byte[] ent = Pfn3Decrypt(blob[cur..(cur + Pfn3EntrySize)], seed, kt);
                        int z = Array.IndexOf(ent, (byte)0, 0, 64);
                        string fname = Encoding.ASCII.GetString(ent, 0, z >= 0 ? z : 64);
                        uint attr = BitConverter.ToUInt32(ent, 0x40);
                        ushort w46 = BitConverter.ToUInt16(ent, 0x46);
                        ushort w48 = BitConverter.ToUInt16(ent, 0x48);
                        ushort w4a = BitConverter.ToUInt16(ent, 0x4A);
                        ushort w50 = BitConverter.ToUInt16(ent, 0x50);
                        uint foff = ((uint)w48 << 16) | w50;
                        uint fsize = ((uint)w4a << 16) | w46;
                        node.Files.Add(new PackFileEntry
                        {
                            NodeName = nname,
                            Name = fname,
                            Attr = attr,
                            Offset = foff,
                            Size = fsize,
                            RawEntry = ent,
                            Data = data[(int)foff..(int)(foff + fsize)]
                        });
                    }
                    node.Pfn3Suffix = blob[cur..];
                }
            }

            int nxtOff = i + 1 < objCnt ? (int)rawObjs[i + 1].off : data.Length;
            int endOwned = (int)(off + sz);
            if (node.Files.Count > 0)
                endOwned = Math.Max(endOwned, node.Files.Max(fe => (int)(fe.Offset + fe.Size)));
            node.ExtraGap = nxtOff > endOwned ? data[endOwned..nxtOff] : Array.Empty<byte>();
            pack.Nodes.Add(node);
        }

        return pack;
    }

    public static byte[] WritePackBytes(I3PackFile pack, byte[] kt)
    {
        ulong strOff = I3R2File.HeaderSize;
        ulong strSz = (ulong)pack.StrBlob.Length;
        uint objCnt = (uint)pack.Nodes.Count;
        ulong objOff = strOff + strSz;
        ulong objSz = (ulong)(objCnt * I3R2File.ObjEntrySize);
        ulong bodyBase = objOff + objSz;

        using var bodyMs = new MemoryStream();
        using var tblMs = new MemoryStream((int)objSz);
        using var tblBw = new BinaryWriter(tblMs, Encoding.ASCII, leaveOpen: true);

        foreach (var node in pack.Nodes)
        {
            ulong nodeAbsOff = bodyBase + (ulong)bodyMs.Position;
            if (!node.IsPfn3)
            {
                bodyMs.Write(node.PrefixBytes);
                bodyMs.Write(node.ExtraGap);
                tblBw.Write(node.TypeIdx);
                tblBw.Write(node.ObjId);
                tblBw.Write(nodeAbsOff);
                tblBw.Write((ulong)node.PrefixBytes.Length);
                continue;
            }

            int nodeSz = node.PrefixBytes.Length + 8 + 2 + node.Files.Count * Pfn3EntrySize + node.Pfn3Suffix.Length;
            ulong curFileAbs = nodeAbsOff + (ulong)nodeSz;
            var newOffsets = new uint[node.Files.Count];
            for (int i = 0; i < node.Files.Count; i++)
            {
                newOffsets[i] = (uint)curFileAbs;
                curFileAbs += (ulong)node.Files[i].Data.Length;
            }

            byte[] hdrPlain = new byte[8];
            Encoding.ASCII.GetBytes("PFN3").CopyTo(hdrPlain, 0);
            BitConverter.GetBytes((uint)node.Files.Count).CopyTo(hdrPlain, 4);
            byte[] hdrEnc = RolBuf(hdrPlain, 3);

            bodyMs.Write(node.PrefixBytes);
            bodyMs.Write(hdrEnc);
            bodyMs.Write(BitConverter.GetBytes(node.Pfn3Seed));
            for (int i = 0; i < node.Files.Count; i++)
            {
                var fe = node.Files[i];
                byte[] entPlain = (byte[])fe.RawEntry.Clone();
                if (entPlain.Length != Pfn3EntrySize) entPlain = new byte[Pfn3EntrySize];
                byte[] nb = Encoding.ASCII.GetBytes(fe.Name);
                Array.Clear(entPlain, 0, 64);
                nb.CopyTo(entPlain, 0);
                uint foff = newOffsets[i];
                uint fsz = (uint)fe.Data.Length;
                BitConverter.GetBytes(fe.Attr).CopyTo(entPlain, 0x40);
                BitConverter.GetBytes((ushort)(fsz & 0xFFFF)).CopyTo(entPlain, 0x46);
                BitConverter.GetBytes((ushort)((foff >> 16) & 0xFFFF)).CopyTo(entPlain, 0x48);
                BitConverter.GetBytes((ushort)((fsz >> 16) & 0xFFFF)).CopyTo(entPlain, 0x4A);
                BitConverter.GetBytes((ushort)(foff & 0xFFFF)).CopyTo(entPlain, 0x50);
                bodyMs.Write(Pfn3Encrypt(entPlain, node.Pfn3Seed, kt));
            }
            bodyMs.Write(node.Pfn3Suffix);

            foreach (var fe in node.Files)
                bodyMs.Write(fe.Data);
            bodyMs.Write(node.ExtraGap);

            tblBw.Write(node.TypeIdx);
            tblBw.Write(node.ObjId);
            tblBw.Write(nodeAbsOff);
            tblBw.Write((ulong)nodeSz);
        }

        tblBw.Flush();
        byte[] hdr = (byte[])pack.Header.Clone();
        BitConverter.GetBytes(strOff).CopyTo(hdr, 0x10);
        BitConverter.GetBytes(strSz).CopyTo(hdr, 0x18);
        BitConverter.GetBytes(objCnt).CopyTo(hdr, 0x20);
        BitConverter.GetBytes(objOff).CopyTo(hdr, 0x24);
        BitConverter.GetBytes(objSz).CopyTo(hdr, 0x2C);

        using var outMs = new MemoryStream();
        outMs.Write(hdr);
        outMs.Write(pack.StrBlob);
        outMs.Write(tblMs.ToArray());
        outMs.Write(bodyMs.ToArray());
        return outMs.ToArray();
    }

    public static void WritePack(I3PackFile pack, string path, byte[] kt)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllBytes(path, WritePackBytes(pack, kt));
    }

    public static byte[] ExtractFileBytes(I3PackFile pack, string fileName, byte[] kt, bool decrypt = true)
    {
        var found = pack.FindFile(fileName) ?? throw new KeyNotFoundException($"'{fileName}' not found in pack.");
        var fe = found.entry;
        if (decrypt && fe.IsEncrypted)
            return DecryptPayload(fe.Data, fe.Attr, kt);
        return (byte[])fe.Data.Clone();
    }

    public static void ReplaceFileBytes(I3PackFile pack, string fileName, byte[] plainBytes, byte[] kt, bool autoEncrypt = true)
    {
        var found = pack.FindFile(fileName) ?? throw new KeyNotFoundException($"'{fileName}' not found in pack.");
        var fe = found.entry;
        byte[] stored = (autoEncrypt && fe.IsEncrypted) ? EncryptPayload(plainBytes, fe.Attr, kt) : (byte[])plainBytes.Clone();
        fe.Data = stored;
        fe.Size = (uint)stored.Length;
    }

    public static void AddFileBytes(I3PackFile pack, string nodeName, string fileName, byte[] plainBytes, byte[] kt, uint attr = 0)
    {
        var node = pack.Nodes.FirstOrDefault(n => n.IsPfn3 && n.Name.Equals(nodeName, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"PFN3 node '{nodeName}' not found.");
        var existing = node.Files.FirstOrDefault(f => f.Name.Equals(fileName, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            ReplaceFileBytes(pack, fileName, plainBytes, kt);
            return;
        }
        byte[] stored = IsPayloadEncrypted(attr) ? EncryptPayload(plainBytes, attr, kt) : (byte[])plainBytes.Clone();
        var rawEnt = new byte[Pfn3EntrySize];
        Encoding.ASCII.GetBytes(fileName).CopyTo(rawEnt, 0);
        node.Files.Add(new PackFileEntry
        {
            NodeName = node.Name,
            Name = fileName,
            Attr = attr,
            Offset = 0,
            Size = (uint)stored.Length,
            RawEntry = rawEnt,
            Data = stored
        });
        node.Files.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
    }

    public static RoundTripResult VerifyPackRoundTrip(string path, byte[] kt)
    {
        byte[] orig = File.ReadAllBytes(path);
        byte[] rebuilt = WritePackBytes(ReadPackBytes(orig, kt), kt);
        return Apf3Codec.CompareBytes(Path.GetFileName(path), orig, rebuilt);
    }

    // ---------------- Emotion.RSC ----------------

    public static List<RscSoundEntry> ReadRscBytes(byte[] data)
    {
        if (data.Length < 8 || Encoding.ASCII.GetString(data, 0, 4) != "RSCF")
            throw new InvalidDataException("Invalid RSCF header.");
        uint cnt = BitConverter.ToUInt32(data, 4);
        var list = new List<RscSoundEntry>((int)cnt);
        int p = 8;
        for (int i = 0; i < cnt; i++)
        {
            if (Encoding.ASCII.GetString(data, p, 4) != "RSC1")
                throw new InvalidDataException($"Expected RSC1 at 0x{p:X}");
            uint rtype = BitConverter.ToUInt32(data, p + 4);
            uint nlen = BitConverter.ToUInt32(data, p + 8);
            uint plen = BitConverter.ToUInt32(data, p + 12);
            uint unk = BitConverter.ToUInt32(data, p + 16);
            p += 20;
            string rname = Encoding.ASCII.GetString(data, p, (int)nlen);
            p += (int)nlen + 1;
            string rpath = Encoding.ASCII.GetString(data, p, (int)plen);
            p += (int)plen + 1;
            float f1 = BitConverter.ToSingle(data, p);
            float f2 = BitConverter.ToSingle(data, p + 4);
            uint u1 = BitConverter.ToUInt32(data, p + 8);
            uint u2 = BitConverter.ToUInt32(data, p + 12);
            p += 16;
            list.Add(new RscSoundEntry { RType = rtype, Name = rname, Path = rpath, Unk = unk, MinDist = f1, MaxDistOrVol = f2, U1 = u1, U2 = u2 });
        }
        return list;
    }

    public static byte[] WriteRscBytes(List<RscSoundEntry> entries)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write(Encoding.ASCII.GetBytes("RSCF"));
        bw.Write((uint)entries.Count);
        foreach (var e in entries)
        {
            byte[] nb = Encoding.ASCII.GetBytes(e.Name);
            byte[] pb = Encoding.ASCII.GetBytes(e.Path.Replace('/', '\\'));
            bw.Write(Encoding.ASCII.GetBytes("RSC1"));
            bw.Write(e.RType);
            bw.Write((uint)nb.Length);
            bw.Write((uint)pb.Length);
            bw.Write(e.Unk);
            bw.Write(nb); bw.Write((byte)0);
            bw.Write(pb); bw.Write((byte)0);
            bw.Write(e.MinDist);
            bw.Write(e.MaxDistOrVol);
            bw.Write(e.U1);
            bw.Write(e.U2);
        }
        bw.Flush();
        return ms.ToArray();
    }

    // ---------------- Emotion.pef ----------------

    public static List<PefEmoteEntry> ParsePefEmotes(byte[] pefBytes)
    {
        if (pefBytes.Length < I3R2File.HeaderSize || Encoding.ASCII.GetString(pefBytes, 0, 4) != "I3R2")
            throw new InvalidDataException("Not a decrypted I3R2 PEF file.");

        ulong strOff = BitConverter.ToUInt64(pefBytes, 0x10);
        ulong strSz = BitConverter.ToUInt64(pefBytes, 0x18);
        uint objCnt = BitConverter.ToUInt32(pefBytes, 0x20);
        ulong objOff = BitConverter.ToUInt64(pefBytes, 0x24);
        string[] strs = Encoding.ASCII.GetString(pefBytes, (int)strOff, (int)strSz)
            .TrimEnd('\0')
            .Split("\r\n");

        var objs = new Dictionary<ulong, (string cn, int off, int sz)>();
        ulong emoteListId = 0;

        for (int i = 0; i < objCnt; i++)
        {
            int eo = (int)objOff + i * I3R2File.ObjEntrySize;
            uint tidx = BitConverter.ToUInt32(pefBytes, eo);
            ulong oid = BitConverter.ToUInt64(pefBytes, eo + 4);
            int off = (int)BitConverter.ToUInt64(pefBytes, eo + 12);
            int sz = (int)BitConverter.ToUInt64(pefBytes, eo + 20);
            string cn = tidx < strs.Length ? strs[tidx] : $"#{tidx}";
            objs[oid] = (cn, off, sz);
            if (cn == "i3RegKey" && sz > 10)
            {
                int nlen = pefBytes[off];
                if (Encoding.ASCII.GetString(pefBytes, off + 1, nlen) == "EmoteList")
                    emoteListId = oid;
            }
        }

        if (emoteListId == 0) throw new InvalidDataException("EmoteList key not found in Emotion.pef");
        var (_, elOff, elSz) = objs[emoteListId];
        byte[] elBlob = pefBytes[elOff..(elOff + elSz)];
        int rgkPos = I3ChrCodec.FindAscii(elBlob, "RGK1");
        int trnPos = I3ChrCodec.FindAscii(elBlob, "TRN3");
        uint childCnt = BitConverter.ToUInt32(elBlob, trnPos + 12);

        var result = new List<PefEmoteEntry>();
        for (int i = 0; i < childCnt; i++)
        {
            uint cid = BitConverter.ToUInt32(elBlob, rgkPos - (int)childCnt * 4 + i * 4);
            var (_, koff, ksz) = objs[cid];
            byte[] kblob = pefBytes[koff..(koff + ksz)];
            int nlen = kblob[0];
            string kname = Encoding.ASCII.GetString(kblob, 1, nlen);
            int krgk = I3ChrCodec.FindAscii(kblob, "RGK1");
            uint fcnt = BitConverter.ToUInt32(kblob, krgk + 4);

            var row = new PefEmoteEntry { KeyId = cid, KeyName = kname };
            for (int f = 0; f < fcnt; f++)
            {
                ulong fid = BitConverter.ToUInt64(kblob, krgk + 16 + f * 8);
                if (!objs.TryGetValue(fid, out var fo)) continue;
                int fnlen = pefBytes[fo.off];
                string fname = Encoding.ASCII.GetString(pefBytes, fo.off + 1, fnlen);
                int rOff = fo.off + 1 + fnlen;
                if (fo.cn == "i3RegINT32")
                {
                    int v = BitConverter.ToInt32(pefBytes, rOff + 4);
                    if (fname == "ItemID") row.ItemId = v;
                    else if (fname == "_UIShapeIndex") row.UIShapeIndex = v;
                    else if (fname == "_UITemplateIndex") row.UITemplateIndex = v;
                }
                else if (fo.cn == "i3RegREAL32" && fname == "PlayTime")
                {
                    row.PlayTime = BitConverter.ToSingle(pefBytes, rOff + 4);
                    row.PlayTimeFileOffset = rOff + 4;
                }
                else if (fo.cn == "i3RegString" && fname == "LinkedToCharaAI")
                {
                    byte[] rslice = pefBytes[rOff..(fo.off + fo.sz)];
                    int rgs = I3ChrCodec.FindAscii(rslice, "RGS3");
                    if (rgs >= 0)
                    {
                        uint slen = BitConverter.ToUInt32(rslice, rgs + 4);
                        row.LinkedToCharaAI = Encoding.Unicode.GetString(rslice, rgs + 8, (int)slen * 2);
                    }
                }
            }
            result.Add(row);
        }
        return result;
    }

    public static byte[] SetPefPlayTime(byte[] pefBytes, string emoteKeyOrAi, float newPlayTime)
    {
        var entries = ParsePefEmotes(pefBytes);
        string key = emoteKeyOrAi.Trim().Replace("_", "").ToLowerInvariant();
        var match = entries.FirstOrDefault(e =>
            e.KeyName.Replace("_", "").ToLowerInvariant() == key ||
            e.LinkedToCharaAI.Replace("_", "").ToLowerInvariant() == key ||
            e.ItemId.ToString() == emoteKeyOrAi.Trim());
        if (match == null)
            throw new KeyNotFoundException($"Emote '{emoteKeyOrAi}' not found in Emotion.pef");
        byte[] copy = (byte[])pefBytes.Clone();
        BitConverter.GetBytes(newPlayTime).CopyTo(copy, match.PlayTimeFileOffset);
        return copy;
    }
}
