using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PBEmoteStudio.Core;

public static class Apf3Flags
{
    public const uint HasT = 0x01;
    public const uint HasR = 0x02;
    public const uint HasS = 0x04;
    public const uint HasTime = 0x08;
    public const uint ConstT = 0x10;
    public const uint ConstR = 0x20;
    public const uint ConstS = 0x40;
}

public sealed class Apf3Track
{
    public uint BoneFlag { get; set; }
    public string BoneName { get; set; } = string.Empty;
    public uint Flags { get; set; }
    public uint KeyCount { get; set; }
    public float FixedTime { get; set; }
    public uint[] StalePtrs { get; set; } = new uint[4];
    public uint Reserved1C { get; set; }
    public float Duration { get; set; }
    public byte[] InterpBytes { get; set; } = { 0x01, 0x01, 0x01, 0x00 };
    public byte[] TailBytes { get; set; } = new byte[32];
    public List<uint> TIndices { get; set; } = new();
    public List<uint> RIndices { get; set; } = new();
    public List<uint> SIndices { get; set; } = new();
    public List<float> Timestamps { get; set; } = new();

    public string ChannelsSummary
    {
        get
        {
            var sb = new StringBuilder();
            if ((Flags & Apf3Flags.HasT) != 0) sb.Append((Flags & Apf3Flags.ConstT) != 0 ? "cT " : "T ");
            if ((Flags & Apf3Flags.HasR) != 0) sb.Append((Flags & Apf3Flags.ConstR) != 0 ? "cR " : "R ");
            if ((Flags & Apf3Flags.HasS) != 0) sb.Append((Flags & Apf3Flags.ConstS) != 0 ? "cS " : "S ");
            if ((Flags & Apf3Flags.HasTime) != 0) sb.Append("VarTime");
            else sb.Append("30fps");
            return sb.ToString().Trim();
        }
    }
}

public sealed class Apf3Animation
{
    public uint EntryVersion { get; set; } = 1;
    public uint Pad { get; set; }
    public string Path { get; set; } = string.Empty;
    public List<Apf3Track> Tracks { get; set; } = new();

    public string ShortName
    {
        get
        {
            string norm = Path.Replace('\\', '/');
            int slash = norm.LastIndexOf('/');
            string file = slash >= 0 ? norm[(slash + 1)..] : norm;
            return file.EndsWith(".i3a", StringComparison.OrdinalIgnoreCase) ? file[..^4] : file;
        }
    }

    public float Duration => Tracks.Count == 0 ? 0f : Tracks.Max(t => t.Duration);

    public Dictionary<string, Apf3Track> BuildTrackMap()
    {
        var map = new Dictionary<string, Apf3Track>(StringComparer.Ordinal);
        foreach (var tr in Tracks)
            map[tr.BoneName] = tr;
        return map;
    }
}

public sealed class Apf3File
{
    public const int HeaderSize = 0xA4;
    public const int TocEntrySize = 0x11C;
    public const int BoneSlotSize = 36;
    public const int TrackDescSize = 72;

    public byte[] HeaderTail { get; set; } = CreateDefaultHeaderTail();
    public List<Vector3> TransPool { get; set; } = new();
    public List<Quaternion> RotPool { get; set; } = new();
    public List<Vector3> ScalePool { get; set; } = new();
    public List<Apf3Animation> Animations { get; set; } = new();

    private static byte[] CreateDefaultHeaderTail()
    {
        var buf = new byte[HeaderSize - 0x24];
        BitConverter.GetBytes(1u).CopyTo(buf, 0x30 - 0x24);
        BitConverter.GetBytes(1u).CopyTo(buf, 0x34 - 0x24);
        return buf;
    }

    public int FindAnimationIndex(string nameOrPath)
    {
        string key = nameOrPath.Trim().Replace('\\', '/');
        for (int i = 0; i < Animations.Count; i++)
        {
            var a = Animations[i];
            if (a.ShortName.Equals(key, StringComparison.OrdinalIgnoreCase) ||
                a.Path.Replace('\\', '/').Equals(key, StringComparison.OrdinalIgnoreCase) ||
                (a.ShortName + ".i3a").Equals(key, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    public Apf3Animation? FindAnimation(string nameOrPath)
    {
        int idx = FindAnimationIndex(nameOrPath);
        return idx >= 0 ? Animations[idx] : null;
    }

    public (Vector3? translation, Quaternion? rotation) SampleTrack(Apf3Track tr, float timeSec)
    {
        int kcnt = (int)tr.KeyCount;
        int k0 = 0, k1 = 0;
        float u = 0f;

        if (kcnt > 1)
        {
            if ((tr.Flags & Apf3Flags.HasTime) != 0 && tr.Timestamps.Count == kcnt)
            {
                if (timeSec <= tr.Timestamps[0])
                {
                    k0 = k1 = 0;
                    u = 0f;
                }
                else if (timeSec >= tr.Timestamps[kcnt - 1])
                {
                    k0 = k1 = kcnt - 1;
                    u = 0f;
                }
                else
                {
                    int lo = 0, hi = kcnt - 1;
                    while (lo + 1 < hi)
                    {
                        int mid = (lo + hi) >> 1;
                        if (tr.Timestamps[mid] <= timeSec) lo = mid;
                        else hi = mid;
                    }
                    k0 = lo;
                    k1 = Math.Min(lo + 1, kcnt - 1);
                    float dt = tr.Timestamps[k1] - tr.Timestamps[k0];
                    u = dt > 1e-7f ? (timeSec - tr.Timestamps[k0]) / dt : 0f;
                }
            }
            else
            {
                float step = tr.FixedTime > 1e-7f ? tr.FixedTime : (1f / 30f);
                float fpos = Math.Clamp(timeSec / step, 0f, kcnt - 1);
                k0 = (int)MathF.Floor(fpos);
                k1 = Math.Min(k0 + 1, kcnt - 1);
                u = fpos - k0;
            }
        }

        Vector3? tOut = null;
        if ((tr.Flags & Apf3Flags.HasT) != 0 && tr.TIndices.Count > 0)
        {
            if ((tr.Flags & Apf3Flags.ConstT) != 0 || tr.TIndices.Count == 1)
                tOut = TransPool[(int)tr.TIndices[0]];
            else
                tOut = Vector3.Lerp(TransPool[(int)tr.TIndices[k0]], TransPool[(int)tr.TIndices[k1]], u);
        }

        Quaternion? rOut = null;
        if ((tr.Flags & Apf3Flags.HasR) != 0 && tr.RIndices.Count > 0)
        {
            if ((tr.Flags & Apf3Flags.ConstR) != 0 || tr.RIndices.Count == 1)
                rOut = RotPool[(int)tr.RIndices[0]];
            else
                rOut = Quaternion.Slerp(RotPool[(int)tr.RIndices[k0]], RotPool[(int)tr.RIndices[k1]], u);
        }

        return (tOut, rOut);
    }
}

public sealed class Apf3JsonTrackDto
{
    [JsonPropertyName("flags")] public uint Flags { get; set; }
    [JsonPropertyName("flags_hex")] public string? FlagsHex { get; set; }
    [JsonPropertyName("key_count")] public uint KeyCount { get; set; }
    [JsonPropertyName("fixed_time")] public float FixedTime { get; set; }
    [JsonPropertyName("duration")] public float Duration { get; set; }
    [JsonPropertyName("const_t")] public bool ConstT { get; set; }
    [JsonPropertyName("const_r")] public bool ConstR { get; set; }
    [JsonPropertyName("const_s")] public bool ConstS { get; set; }
    [JsonPropertyName("times")] public List<float>? Times { get; set; }
    [JsonPropertyName("translations")] public List<float[]>? Translations { get; set; }
    [JsonPropertyName("rotations_xyzw")] public List<float[]>? RotationsXyzw { get; set; }
    [JsonPropertyName("scales")] public List<float[]>? Scales { get; set; }
}

public sealed class Apf3JsonAnimDto
{
    [JsonPropertyName("format")] public string Format { get; set; } = "pb_emote_apf3_anim_v1";
    [JsonPropertyName("path")] public string Path { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("entry_version")] public uint EntryVersion { get; set; } = 1;
    [JsonPropertyName("bone_count")] public int BoneCount { get; set; }
    [JsonPropertyName("bone_order")] public List<string> BoneOrder { get; set; } = new();
    [JsonPropertyName("duration")] public float Duration { get; set; }
    [JsonPropertyName("fps_hint")] public float FpsHint { get; set; } = 30f;
    [JsonPropertyName("coordinate_system")] public string CoordinateSystem { get; set; } =
        "Right-Handed Z-Up (+X Right, +Y Forward, +Z Up), quaternion xyzw, M_bl = M_i3^T";
    [JsonPropertyName("tracks")] public Dictionary<string, Apf3JsonTrackDto> Tracks { get; set; } = new();
}

public sealed record RoundTripResult(
    string Label,
    long OriginalSize,
    long RebuiltSize,
    string OriginalSha256,
    string RebuiltSha256,
    bool ExactMatch,
    int FirstDiffOffset);

public static class Apf3Codec
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static Apf3File Read(string path) => ReadBytes(File.ReadAllBytes(path));

    public static Apf3File ReadBytes(byte[] data)
    {
        if (data.Length < Apf3File.HeaderSize)
            throw new InvalidDataException($"File too small for APF3 header ({data.Length} B)");
        if (Encoding.ASCII.GetString(data, 0, 4) != "APF3")
            throw new InvalidDataException("Invalid APF3 magic");

        uint animCnt = BitConverter.ToUInt32(data, 0x04);
        uint tCnt = BitConverter.ToUInt32(data, 0x08);
        uint rCnt = BitConverter.ToUInt32(data, 0x0C);
        uint sCnt = BitConverter.ToUInt32(data, 0x10);
        ulong dataOff = BitConverter.ToUInt64(data, 0x14);
        ulong dataSz = BitConverter.ToUInt64(data, 0x1C);

        ulong expOff = (ulong)(Apf3File.HeaderSize + animCnt * Apf3File.TocEntrySize);
        if (dataOff != expOff)
            throw new InvalidDataException($"Unexpected APF3 data_offset 0x{dataOff:X} != 0x{expOff:X}");
        if (dataOff + dataSz != (ulong)data.Length)
            throw new InvalidDataException("APF3 data_offset + data_size != EOF");

        var apf = new Apf3File
        {
            HeaderTail = data[0x24..Apf3File.HeaderSize],
            TransPool = new List<Vector3>((int)tCnt),
            RotPool = new List<Quaternion>((int)rCnt),
            ScalePool = new List<Vector3>((int)sCnt),
            Animations = new List<Apf3Animation>((int)animCnt)
        };

        var toc = new List<(uint ver, uint bcnt, uint pad, ulong relOff, string path)>((int)animCnt);
        for (int i = 0; i < animCnt; i++)
        {
            int eo = Apf3File.HeaderSize + i * Apf3File.TocEntrySize;
            uint ver = BitConverter.ToUInt32(data, eo);
            if (ver != 1)
                throw new NotSupportedException($"APF3 entry[{i}] version {ver} is compressed; only ver=1 Emote packs are supported.");
            uint bcnt = BitConverter.ToUInt32(data, eo + 4);
            uint pad = BitConverter.ToUInt32(data, eo + 8);
            ulong relOff = BitConverter.ToUInt64(data, eo + 12);
            string p = ReadNullTerminatedAscii(data, eo + 20, 264);
            toc.Add((ver, bcnt, pad, relOff, p));
        }

        int curPool = (int)dataOff;
        for (int i = 0; i < tCnt; i++, curPool += 12)
            apf.TransPool.Add(new Vector3(
                BitConverter.ToSingle(data, curPool),
                BitConverter.ToSingle(data, curPool + 4),
                BitConverter.ToSingle(data, curPool + 8)));
        for (int i = 0; i < rCnt; i++, curPool += 16)
            apf.RotPool.Add(new Quaternion(
                BitConverter.ToSingle(data, curPool),
                BitConverter.ToSingle(data, curPool + 4),
                BitConverter.ToSingle(data, curPool + 8),
                BitConverter.ToSingle(data, curPool + 12)));
        for (int i = 0; i < sCnt; i++, curPool += 12)
            apf.ScalePool.Add(new Vector3(
                BitConverter.ToSingle(data, curPool),
                BitConverter.ToSingle(data, curPool + 4),
                BitConverter.ToSingle(data, curPool + 8)));

        for (int i = 0; i < toc.Count; i++)
        {
            var (ver, bcnt, pad, relOff, path) = toc[i];
            int abase = (int)(dataOff + relOff);
            int aend = i + 1 < toc.Count ? (int)(dataOff + toc[i + 1].relOff) : data.Length;

            var boneSlots = new (uint flag, string name)[bcnt];
            for (int bi = 0; bi < bcnt; bi++)
            {
                int bo = abase + bi * Apf3File.BoneSlotSize;
                uint bf = BitConverter.ToUInt32(data, bo);
                string bn = ReadNullTerminatedAscii(data, bo + 4, 32);
                boneSlots[bi] = (bf, bn);
            }

            int descBase = abase + (int)bcnt * Apf3File.BoneSlotSize;
            int cur = descBase + (int)bcnt * Apf3File.TrackDescSize;
            var anim = new Apf3Animation { EntryVersion = ver, Pad = pad, Path = path };

            for (int bi = 0; bi < bcnt; bi++)
            {
                int to = descBase + bi * Apf3File.TrackDescSize;
                uint flags = BitConverter.ToUInt32(data, to);
                uint kcnt = BitConverter.ToUInt32(data, to + 4);
                float fixedTime = BitConverter.ToSingle(data, to + 8);
                var stale = new[]
                {
                    BitConverter.ToUInt32(data, to + 12),
                    BitConverter.ToUInt32(data, to + 16),
                    BitConverter.ToUInt32(data, to + 20),
                    BitConverter.ToUInt32(data, to + 24)
                };
                uint res1c = BitConverter.ToUInt32(data, to + 28);
                float dur = BitConverter.ToSingle(data, to + 32);
                byte[] interp = data[(to + 36)..(to + 40)];
                byte[] tail = data[(to + 40)..(to + 72)];

                var tr = new Apf3Track
                {
                    BoneFlag = boneSlots[bi].flag,
                    BoneName = boneSlots[bi].name,
                    Flags = flags,
                    KeyCount = kcnt,
                    FixedTime = fixedTime,
                    StalePtrs = stale,
                    Reserved1C = res1c,
                    Duration = dur,
                    InterpBytes = interp,
                    TailBytes = tail
                };

                if ((flags & Apf3Flags.HasT) != 0)
                {
                    int nc = (flags & Apf3Flags.ConstT) != 0 ? 1 : (int)kcnt;
                    for (int k = 0; k < nc; k++, cur += 4)
                        tr.TIndices.Add(BitConverter.ToUInt32(data, cur));
                }
                if ((flags & Apf3Flags.HasR) != 0)
                {
                    int nc = (flags & Apf3Flags.ConstR) != 0 ? 1 : (int)kcnt;
                    for (int k = 0; k < nc; k++, cur += 4)
                        tr.RIndices.Add(BitConverter.ToUInt32(data, cur));
                }
                if ((flags & Apf3Flags.HasS) != 0)
                {
                    int nc = (flags & Apf3Flags.ConstS) != 0 ? 1 : (int)kcnt;
                    for (int k = 0; k < nc; k++, cur += 4)
                        tr.SIndices.Add(BitConverter.ToUInt32(data, cur));
                }
                if ((flags & Apf3Flags.HasTime) != 0)
                {
                    for (int k = 0; k < kcnt; k++, cur += 4)
                        tr.Timestamps.Add(BitConverter.ToSingle(data, cur));
                }
                anim.Tracks.Add(tr);
            }

            if (cur != aend)
                throw new InvalidDataException($"APF3 '{path}' end mismatch: parsed=0x{cur:X}, expected=0x{aend:X}");
            apf.Animations.Add(anim);
        }

        return apf;
    }

    public static byte[] WriteBytes(Apf3File apf)
    {
        uint animCnt = (uint)apf.Animations.Count;
        ulong dataOff = (ulong)(Apf3File.HeaderSize + animCnt * Apf3File.TocEntrySize);

        using var bodyMs = new MemoryStream();
        using var bodyBw = new BinaryWriter(bodyMs, Encoding.ASCII, leaveOpen: true);

        foreach (var v in apf.TransPool) { bodyBw.Write(v.X); bodyBw.Write(v.Y); bodyBw.Write(v.Z); }
        foreach (var q in apf.RotPool) { bodyBw.Write(q.X); bodyBw.Write(q.Y); bodyBw.Write(q.Z); bodyBw.Write(q.W); }
        foreach (var s in apf.ScalePool) { bodyBw.Write(s.X); bodyBw.Write(s.Y); bodyBw.Write(s.Z); }

        using var tocMs = new MemoryStream();
        using var tocBw = new BinaryWriter(tocMs, Encoding.ASCII, leaveOpen: true);

        foreach (var anim in apf.Animations)
        {
            ulong relOff = (ulong)bodyMs.Position;
            tocBw.Write(anim.EntryVersion);
            tocBw.Write((uint)anim.Tracks.Count);
            tocBw.Write(anim.Pad);
            tocBw.Write(relOff);
            WriteFixedAscii(tocBw, anim.Path, 264);

            foreach (var tr in anim.Tracks)
            {
                bodyBw.Write(tr.BoneFlag);
                WriteFixedAscii(bodyBw, tr.BoneName, 32);
            }

            foreach (var tr in anim.Tracks)
            {
                bodyBw.Write(tr.Flags);
                bodyBw.Write(tr.KeyCount);
                bodyBw.Write(tr.FixedTime);
                bodyBw.Write(tr.StalePtrs[0]);
                bodyBw.Write(tr.StalePtrs[1]);
                bodyBw.Write(tr.StalePtrs[2]);
                bodyBw.Write(tr.StalePtrs[3]);
                bodyBw.Write(tr.Reserved1C);
                bodyBw.Write(tr.Duration);
                bodyBw.Write(tr.InterpBytes);
                bodyBw.Write(tr.TailBytes);
            }

            foreach (var tr in anim.Tracks)
            {
                if ((tr.Flags & Apf3Flags.HasT) != 0)
                    foreach (uint idx in tr.TIndices) bodyBw.Write(idx);
                if ((tr.Flags & Apf3Flags.HasR) != 0)
                    foreach (uint idx in tr.RIndices) bodyBw.Write(idx);
                if ((tr.Flags & Apf3Flags.HasS) != 0)
                    foreach (uint idx in tr.SIndices) bodyBw.Write(idx);
                if ((tr.Flags & Apf3Flags.HasTime) != 0)
                    foreach (float tm in tr.Timestamps) bodyBw.Write(tm);
            }
        }

        bodyBw.Flush();
        tocBw.Flush();
        byte[] bodyBytes = bodyMs.ToArray();
        byte[] tocBytes = tocMs.ToArray();

        using var outMs = new MemoryStream(Apf3File.HeaderSize + tocBytes.Length + bodyBytes.Length);
        using var outBw = new BinaryWriter(outMs, Encoding.ASCII, leaveOpen: true);
        outBw.Write(Encoding.ASCII.GetBytes("APF3"));
        outBw.Write(animCnt);
        outBw.Write((uint)apf.TransPool.Count);
        outBw.Write((uint)apf.RotPool.Count);
        outBw.Write((uint)apf.ScalePool.Count);
        outBw.Write(dataOff);
        outBw.Write((ulong)bodyBytes.Length);
        outBw.Write(apf.HeaderTail);
        outBw.Write(tocBytes);
        outBw.Write(bodyBytes);
        outBw.Flush();
        return outMs.ToArray();
    }

    public static void Write(Apf3File apf, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllBytes(path, WriteBytes(apf));
    }

    public static Apf3File RebuildPools(Apf3File source)
    {
        var dst = new Apf3File { HeaderTail = (byte[])source.HeaderTail.Clone() };
        var tMap = new Dictionary<(uint, uint, uint), uint>();
        var rMap = new Dictionary<(uint, uint, uint, uint), uint>();
        var sMap = new Dictionary<(uint, uint, uint), uint>();

        uint InternVec3(Vector3 v, Dictionary<(uint, uint, uint), uint> map, List<Vector3> pool)
        {
            var key = (BitConverter.SingleToUInt32Bits(v.X), BitConverter.SingleToUInt32Bits(v.Y), BitConverter.SingleToUInt32Bits(v.Z));
            if (!map.TryGetValue(key, out uint idx))
            {
                idx = (uint)pool.Count;
                map[key] = idx;
                pool.Add(v);
            }
            return idx;
        }

        uint InternQuat(Quaternion q)
        {
            var key = (BitConverter.SingleToUInt32Bits(q.X), BitConverter.SingleToUInt32Bits(q.Y),
                       BitConverter.SingleToUInt32Bits(q.Z), BitConverter.SingleToUInt32Bits(q.W));
            if (!rMap.TryGetValue(key, out uint idx))
            {
                idx = (uint)dst.RotPool.Count;
                rMap[key] = idx;
                dst.RotPool.Add(q);
            }
            return idx;
        }

        foreach (var anim in source.Animations)
        {
            var na = new Apf3Animation { EntryVersion = anim.EntryVersion, Pad = anim.Pad, Path = anim.Path };
            foreach (var tr in anim.Tracks)
            {
                var nt = new Apf3Track
                {
                    BoneFlag = tr.BoneFlag,
                    BoneName = tr.BoneName,
                    Flags = tr.Flags,
                    KeyCount = tr.KeyCount,
                    FixedTime = tr.FixedTime,
                    StalePtrs = (uint[])tr.StalePtrs.Clone(),
                    Reserved1C = tr.Reserved1C,
                    Duration = tr.Duration,
                    InterpBytes = (byte[])tr.InterpBytes.Clone(),
                    TailBytes = (byte[])tr.TailBytes.Clone(),
                    Timestamps = new List<float>(tr.Timestamps)
                };
                if ((tr.Flags & Apf3Flags.HasT) != 0)
                    foreach (uint i in tr.TIndices) nt.TIndices.Add(InternVec3(source.TransPool[(int)i], tMap, dst.TransPool));
                if ((tr.Flags & Apf3Flags.HasR) != 0)
                    foreach (uint i in tr.RIndices) nt.RIndices.Add(InternQuat(source.RotPool[(int)i]));
                if ((tr.Flags & Apf3Flags.HasS) != 0)
                    foreach (uint i in tr.SIndices) nt.SIndices.Add(InternVec3(source.ScalePool[(int)i], sMap, dst.ScalePool));
                na.Tracks.Add(nt);
            }
            dst.Animations.Add(na);
        }

        return dst;
    }

    public static Apf3JsonAnimDto ExportAnimationToDto(Apf3File apf, string nameOrPath)
    {
        var anim = apf.FindAnimation(nameOrPath) ?? throw new KeyNotFoundException($"Animation '{nameOrPath}' not found.");
        var dto = new Apf3JsonAnimDto
        {
            Path = anim.Path,
            Name = anim.ShortName,
            EntryVersion = anim.EntryVersion,
            BoneCount = anim.Tracks.Count,
            BoneOrder = anim.Tracks.Select(t => t.BoneName).ToList(),
            Duration = anim.Duration
        };

        foreach (var tr in anim.Tracks)
        {
            var td = new Apf3JsonTrackDto
            {
                Flags = tr.Flags,
                FlagsHex = $"0x{tr.Flags:X2}",
                KeyCount = tr.KeyCount,
                FixedTime = tr.FixedTime,
                Duration = tr.Duration,
                ConstT = (tr.Flags & Apf3Flags.ConstT) != 0,
                ConstR = (tr.Flags & Apf3Flags.ConstR) != 0,
                ConstS = (tr.Flags & Apf3Flags.ConstS) != 0,
                Times = (tr.Flags & Apf3Flags.HasTime) != 0 ? new List<float>(tr.Timestamps) : null,
                Translations = (tr.Flags & Apf3Flags.HasT) != 0
                    ? tr.TIndices.Select(i => { var v = apf.TransPool[(int)i]; return new[] { v.X, v.Y, v.Z }; }).ToList()
                    : null,
                RotationsXyzw = (tr.Flags & Apf3Flags.HasR) != 0
                    ? tr.RIndices.Select(i => { var q = apf.RotPool[(int)i]; return new[] { q.X, q.Y, q.Z, q.W }; }).ToList()
                    : null,
                Scales = (tr.Flags & Apf3Flags.HasS) != 0
                    ? tr.SIndices.Select(i => { var s = apf.ScalePool[(int)i]; return new[] { s.X, s.Y, s.Z }; }).ToList()
                    : null
            };
            dto.Tracks[tr.BoneName] = td;
        }
        return dto;
    }

    public static void ExportAnimationToJson(Apf3File apf, string nameOrPath, string outJsonPath)
    {
        var dto = ExportAnimationToDto(apf, nameOrPath);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outJsonPath))!);
        File.WriteAllText(outJsonPath, JsonSerializer.Serialize(dto, JsonOpts), new UTF8Encoding(false));
    }

    public static Apf3File InjectFromJson(
        Apf3File baseApf,
        string jsonPath,
        string? replaceName = null,
        string? newPath = null,
        bool addNew = false,
        bool normalizeQuats = true,
        float rootZScale = 1.0f)
    {
        var dto = JsonSerializer.Deserialize<Apf3JsonAnimDto>(File.ReadAllText(jsonPath, Encoding.UTF8))
            ?? throw new InvalidDataException("Failed to deserialize APF3 JSON");

        var rebuilt = RebuildPools(baseApf);
        var tMap = new Dictionary<(uint, uint, uint), uint>();
        for (int i = 0; i < rebuilt.TransPool.Count; i++)
        {
            var v = rebuilt.TransPool[i];
            tMap.TryAdd((BitConverter.SingleToUInt32Bits(v.X), BitConverter.SingleToUInt32Bits(v.Y), BitConverter.SingleToUInt32Bits(v.Z)), (uint)i);
        }
        var rMap = new Dictionary<(uint, uint, uint, uint), uint>();
        for (int i = 0; i < rebuilt.RotPool.Count; i++)
        {
            var q = rebuilt.RotPool[i];
            rMap.TryAdd((BitConverter.SingleToUInt32Bits(q.X), BitConverter.SingleToUInt32Bits(q.Y),
                         BitConverter.SingleToUInt32Bits(q.Z), BitConverter.SingleToUInt32Bits(q.W)), (uint)i);
        }
        var sMap = new Dictionary<(uint, uint, uint), uint>();
        for (int i = 0; i < rebuilt.ScalePool.Count; i++)
        {
            var s = rebuilt.ScalePool[i];
            sMap.TryAdd((BitConverter.SingleToUInt32Bits(s.X), BitConverter.SingleToUInt32Bits(s.Y), BitConverter.SingleToUInt32Bits(s.Z)), (uint)i);
        }

        uint InternVec3(Vector3 v, Dictionary<(uint, uint, uint), uint> map, List<Vector3> pool)
        {
            var key = (BitConverter.SingleToUInt32Bits(v.X), BitConverter.SingleToUInt32Bits(v.Y), BitConverter.SingleToUInt32Bits(v.Z));
            if (!map.TryGetValue(key, out uint idx))
            {
                idx = (uint)pool.Count;
                map[key] = idx;
                pool.Add(v);
            }
            return idx;
        }

        uint InternQuat(Quaternion q)
        {
            if (normalizeQuats)
            {
                float len = q.Length();
                q = len > 1e-8f ? Quaternion.Normalize(q) : Quaternion.Identity;
            }
            var key = (BitConverter.SingleToUInt32Bits(q.X), BitConverter.SingleToUInt32Bits(q.Y),
                       BitConverter.SingleToUInt32Bits(q.Z), BitConverter.SingleToUInt32Bits(q.W));
            if (!rMap.TryGetValue(key, out uint idx))
            {
                idx = (uint)rebuilt.RotPool.Count;
                rMap[key] = idx;
                rebuilt.RotPool.Add(q);
            }
            return idx;
        }

        List<string> boneOrder = dto.BoneOrder.Count > 0 ? new List<string>(dto.BoneOrder) : dto.Tracks.Keys.ToList();
        int targetIdx = -1;
        string targetPath = newPath ?? (string.IsNullOrWhiteSpace(dto.Path) ? $"chara/swat_male/emote/{dto.Name}.i3a" : dto.Path);

        if (!addNew)
        {
            string lookup = replaceName ?? (!string.IsNullOrWhiteSpace(dto.Name) ? dto.Name : dto.Path);
            targetIdx = rebuilt.FindAnimationIndex(lookup);
            if (targetIdx < 0)
                throw new KeyNotFoundException($"Target animation '{lookup}' not found for replacement.");
            var existing = rebuilt.Animations[targetIdx];
            targetPath = newPath ?? existing.Path;
            var existingBones = existing.Tracks.Select(t => t.BoneName).ToList();
            if (existingBones.Count == dto.Tracks.Count && existingBones.All(b => dto.Tracks.ContainsKey(b)))
                boneOrder = existingBones;
        }

        var newAnim = new Apf3Animation { EntryVersion = 1, Pad = 0, Path = targetPath };
        foreach (string bn in boneOrder)
        {
            if (!dto.Tracks.TryGetValue(bn, out var td)) continue;
            uint kcnt = td.KeyCount;
            if (kcnt == 0)
            {
                kcnt = (uint)Math.Max(1, Math.Max(
                    td.RotationsXyzw?.Count ?? 0,
                    Math.Max(td.Translations?.Count ?? 0, td.Times?.Count ?? 0)));
            }

            uint flags = 0;
            var tr = new Apf3Track { BoneFlag = 0, BoneName = bn, KeyCount = kcnt };

            if (td.Translations is { Count: > 0 })
            {
                flags |= Apf3Flags.HasT;
                bool isConst = td.ConstT || (td.Translations.Count == 1 && kcnt > 1);
                if (isConst) flags |= Apf3Flags.ConstT;
                int count = isConst ? 1 : td.Translations.Count;
                for (int i = 0; i < count; i++)
                {
                    var a = td.Translations[i];
                    float z = bn == "Root" ? a[2] * rootZScale : a[2];
                    tr.TIndices.Add(InternVec3(new Vector3(a[0], a[1], z), tMap, rebuilt.TransPool));
                }
            }
            else if (td.ConstT)
            {
                flags |= Apf3Flags.ConstT;
            }

            if (td.RotationsXyzw is { Count: > 0 })
            {
                flags |= Apf3Flags.HasR;
                bool isConst = td.ConstR || td.RotationsXyzw.Count == 1;
                if (isConst) flags |= Apf3Flags.ConstR;
                int count = isConst ? 1 : td.RotationsXyzw.Count;
                for (int i = 0; i < count; i++)
                {
                    var a = td.RotationsXyzw[i];
                    tr.RIndices.Add(InternQuat(new Quaternion(a[0], a[1], a[2], a[3])));
                }
            }
            else if (td.ConstR)
            {
                flags |= Apf3Flags.ConstR;
            }

            if (td.Scales is { Count: > 0 })
            {
                flags |= Apf3Flags.HasS;
                bool isConst = td.ConstS || td.Scales.Count == 1;
                if (isConst) flags |= Apf3Flags.ConstS;
                int count = isConst ? 1 : td.Scales.Count;
                for (int i = 0; i < count; i++)
                {
                    var a = td.Scales[i];
                    tr.SIndices.Add(InternVec3(new Vector3(a[0], a[1], a[2]), sMap, rebuilt.ScalePool));
                }
            }
            else if (td.ConstS)
            {
                flags |= Apf3Flags.ConstS;
            }

            if (td.Times is { Count: > 0 })
            {
                flags |= Apf3Flags.HasTime;
                tr.Timestamps.AddRange(td.Times);
                tr.FixedTime = 0f;
            }
            else
            {
                tr.FixedTime = td.FixedTime > 0f ? td.FixedTime : (1f / 30f);
            }

            tr.Flags = flags;
            tr.Duration = td.Duration > 0f ? td.Duration : (tr.Timestamps.Count > 0 ? tr.Timestamps[^1] : Math.Max(0f, (kcnt - 1) * tr.FixedTime));
            newAnim.Tracks.Add(tr);
        }

        if (targetIdx >= 0) rebuilt.Animations[targetIdx] = newAnim;
        else rebuilt.Animations.Add(newAnim);

        return RebuildPools(rebuilt);
    }

    public static RoundTripResult VerifyRoundTrip(string path)
    {
        byte[] orig = File.ReadAllBytes(path);
        byte[] rebuilt = WriteBytes(ReadBytes(orig));
        return CompareBytes(Path.GetFileName(path), orig, rebuilt);
    }

    public static RoundTripResult CompareBytes(string label, byte[] orig, byte[] rebuilt)
    {
        string h1 = Convert.ToHexString(SHA256.HashData(orig));
        string h2 = Convert.ToHexString(SHA256.HashData(rebuilt));
        int diff = -1;
        if (!orig.AsSpan().SequenceEqual(rebuilt))
        {
            int lim = Math.Min(orig.Length, rebuilt.Length);
            diff = lim;
            for (int i = 0; i < lim; i++)
                if (orig[i] != rebuilt[i]) { diff = i; break; }
        }
        return new RoundTripResult(label, orig.Length, rebuilt.Length, h1, h2, diff == -1, diff);
    }

    private static string ReadNullTerminatedAscii(byte[] data, int offset, int maxLen)
    {
        int len = 0;
        while (len < maxLen && offset + len < data.Length && data[offset + len] != 0) len++;
        return Encoding.ASCII.GetString(data, offset, len);
    }

    private static void WriteFixedAscii(BinaryWriter bw, string value, int totalBytes)
    {
        byte[] raw = Encoding.ASCII.GetBytes(value);
        if (raw.Length >= totalBytes)
            throw new ArgumentException($"String '{value}' exceeds fixed length {totalBytes}");
        bw.Write(raw);
        for (int i = raw.Length; i < totalBytes; i++) bw.Write((byte)0);
    }
}
