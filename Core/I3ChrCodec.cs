using System.IO;
using System.Text;

namespace PBEmoteStudio.Core;

public sealed class I3R2Object
{
    public string TypeName { get; set; } = string.Empty;
    public ulong ObjId { get; set; }
    public ulong ReportedSize { get; set; }
    public byte[] Payload { get; set; } = Array.Empty<byte>();
    public string? ExtPath { get; set; }

    public bool IsExternal => (ObjId & 0x80000000UL) != 0;
    public ushort LowId => (ushort)(ObjId & 0xFFFFUL);
}

public sealed class I3R2File
{
    public const int HeaderSize = 0xB8;
    public const int ObjEntrySize = 28;

    public ushort VerMajor { get; set; } = 1;
    public ushort VerMinor { get; set; } = 9;
    public uint RootId { get; set; } = 2;
    public byte[] HeaderTail { get; set; } = new byte[HeaderSize - 0x38];
    public List<string> Strings { get; set; } = new();
    public bool StringTrailingCrLf { get; set; } = true;
    public List<I3R2Object> Objects { get; set; } = new();

    public Dictionary<ulong, I3R2Object> ById() => Objects.ToDictionary(o => o.ObjId);

    public ushort NextLowId() => Objects.Count == 0 ? (ushort)1 : (ushort)(Objects.Max(o => o.LowId) + 1);

    public int InternString(string s)
    {
        int idx = Strings.IndexOf(s);
        if (idx >= 0) return idx;
        Strings.Add(s);
        return Strings.Count - 1;
    }

    public ulong MakeExternalId(string pathStr, ushort? lowId = null)
    {
        int sidx = InternString(pathStr);
        ushort lid = lowId ?? NextLowId();
        return 0x80000000UL | (((ulong)sidx & 0x7FFFUL) << 16) | lid;
    }
}

public sealed class EmoteTimeEventInfo
{
    public ulong TsiId { get; set; }
    public float StartTime { get; set; }
    public float Duration { get; set; }
    public ulong TargetRef { get; set; }
    public string Kind { get; set; } = string.Empty; // "sound" or "prop"
    public string NodeName { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public ulong SpiId { get; set; }
    public ulong SoundRef { get; set; }
}

public sealed class EmoteChrEntry
{
    public string Name { get; set; } = string.Empty;
    public ulong CtxId { get; set; }
    public ulong AiId { get; set; }
    public ulong StateId { get; set; }
    public ulong AnimRef { get; set; }
    public float AnimScale { get; set; } = 1f;
    public float StateDuration { get; set; }
    public string AnimPath { get; set; } = string.Empty;
    public ulong TimeSeqId { get; set; }
    public List<EmoteTimeEventInfo> Events { get; set; } = new();

    public EmoteTimeEventInfo? SoundEvent => Events.FirstOrDefault(e => e.Kind == "sound");
    public EmoteTimeEventInfo? PropEvent => Events.FirstOrDefault(e => e.Kind == "prop");
}

public static class I3ChrCodec
{
    private static readonly byte[] Spi1Template = Convert.FromHexString(
        "53504931020101000000040100000000" +
        "00000000000000006400000064000000" +
        "00000000000040400000484200000000" +
        "00000000000000000000000000000000" +
        "0000803f000000000000000000000000" +
        "00000000680100006801000064000000" +
        "cdcccc3d00000000ffffffff00000000" +
        "00000000000000000000000000000000" +
        "0000000000000000");

    public static I3R2File Read(string path) => ReadBytes(File.ReadAllBytes(path));

    public static I3R2File ReadBytes(byte[] data)
    {
        if (data.Length < I3R2File.HeaderSize || Encoding.ASCII.GetString(data, 0, 4) != "I3R2")
            throw new InvalidDataException("Not a valid I3R2 file.");

        ushort verMaj = BitConverter.ToUInt16(data, 0x08);
        ushort verMin = BitConverter.ToUInt16(data, 0x0A);
        uint strCnt = BitConverter.ToUInt32(data, 0x0C);
        ulong strOff = BitConverter.ToUInt64(data, 0x10);
        ulong strSz = BitConverter.ToUInt64(data, 0x18);
        uint objCnt = BitConverter.ToUInt32(data, 0x20);
        ulong objOff = BitConverter.ToUInt64(data, 0x24);
        uint rootId = BitConverter.ToUInt32(data, 0x34);

        string rawStr = Encoding.ASCII.GetString(data, (int)strOff, (int)strSz);
        string stripped = rawStr.TrimEnd('\0');
        bool trailing = stripped.EndsWith("\r\n", StringComparison.Ordinal);
        string trimmed = trailing ? stripped[..^2] : stripped;
        var strings = trimmed.Length == 0
            ? new List<string>()
            : trimmed.Split("\r\n").Select(s => s.Replace("\0", "")).ToList();
        if (strings.Count > strCnt) strings = strings.Take((int)strCnt).ToList();

        var rawEntries = new (uint tidx, ulong oid, ulong off, ulong rsz)[objCnt];
        for (int i = 0; i < objCnt; i++)
        {
            int eo = (int)objOff + i * I3R2File.ObjEntrySize;
            rawEntries[i] = (
                BitConverter.ToUInt32(data, eo),
                BitConverter.ToUInt64(data, eo + 4),
                BitConverter.ToUInt64(data, eo + 12),
                BitConverter.ToUInt64(data, eo + 20)
            );
        }

        var file = new I3R2File
        {
            VerMajor = verMaj,
            VerMinor = verMin,
            RootId = rootId,
            HeaderTail = data[0x38..I3R2File.HeaderSize],
            Strings = strings,
            StringTrailingCrLf = trailing,
            Objects = new List<I3R2Object>((int)objCnt)
        };

        for (int i = 0; i < objCnt; i++)
        {
            var (tidx, oid, off, rsz) = rawEntries[i];
            int nxtOff = i + 1 < objCnt ? (int)rawEntries[i + 1].off : data.Length;
            byte[] payload = data[(int)off..nxtOff];
            string tname = tidx < strings.Count ? strings[(int)tidx] : $"#{tidx}";
            string? extPath = null;
            if ((oid & 0x80000000UL) != 0)
            {
                int sidx = (int)((oid >> 16) & 0x7FFFUL);
                if (sidx < strings.Count) extPath = strings[sidx];
            }
            file.Objects.Add(new I3R2Object
            {
                TypeName = tname,
                ObjId = oid,
                ReportedSize = rsz,
                Payload = payload,
                ExtPath = extPath
            });
        }

        return file;
    }

    public static byte[] WriteBytes(I3R2File f)
    {
        for (int i = 0; i < f.Strings.Count; i++)
            f.Strings[i] = f.Strings[i].Replace("\0", "");

        foreach (var o in f.Objects)
        {
            o.TypeName = o.TypeName.Replace("\0", "");
            f.InternString(o.TypeName);
            if (o.IsExternal && o.ExtPath is not null)
            {
                o.ExtPath = o.ExtPath.Replace("\0", "");
                int sidx = f.InternString(o.ExtPath);
                o.ObjId = 0x80000000UL | (((ulong)sidx & 0x7FFFUL) << 16) | (o.ObjId & 0xFFFFUL);
            }
        }

        // I3R2 ver >= 1.8 requires strict 1..N ordering by low_id for FindObjectByID array indexing
        f.Objects.Sort((a, b) => a.LowId.CompareTo(b.LowId));
        if (f.VerMajor > 1 || (f.VerMajor == 1 && f.VerMinor >= 8))
        {
            for (int i = 0; i < f.Objects.Count; i++)
            {
                if (f.Objects[i].LowId != i + 1)
                {
                    throw new InvalidDataException(
                        $"I3R2 v{f.VerMajor}.{f.VerMinor} requires contiguous object LowIds 1..{f.Objects.Count}, " +
                        $"but index {i} has LowId {f.Objects[i].LowId} ({f.Objects[i].TypeName}).");
                }
            }
        }

        string strJoined = string.Join("\r\n", f.Strings) + "\0\0";
        byte[] strBlob = Encoding.ASCII.GetBytes(strJoined);

        ulong strOff = I3R2File.HeaderSize;
        ulong strSz = (ulong)strBlob.Length;
        uint objCnt = (uint)f.Objects.Count;
        ulong objOff = strOff + strSz;
        ulong objSz = (ulong)(objCnt * I3R2File.ObjEntrySize);
        ulong payloadBase = objOff + objSz;

        var strToIdx = new Dictionary<string, uint>(f.Strings.Count);
        for (int i = 0; i < f.Strings.Count; i++) strToIdx.TryAdd(f.Strings[i], (uint)i);

        using var tblMs = new MemoryStream((int)objSz);
        using var tblBw = new BinaryWriter(tblMs, Encoding.ASCII, leaveOpen: true);
        using var payMs = new MemoryStream();

        foreach (var o in f.Objects)
        {
            uint tidx = strToIdx[o.TypeName];
            ulong curOff = payloadBase + (ulong)payMs.Position;
            tblBw.Write(tidx);
            tblBw.Write(o.ObjId);
            tblBw.Write(curOff);
            tblBw.Write(o.ReportedSize);
            payMs.Write(o.Payload, 0, o.Payload.Length);
        }
        tblBw.Flush();

        using var outMs = new MemoryStream();
        using var outBw = new BinaryWriter(outMs, Encoding.ASCII, leaveOpen: true);
        outBw.Write(Encoding.ASCII.GetBytes("I3R2"));
        outBw.Write(0u);
        outBw.Write(f.VerMajor);
        outBw.Write(f.VerMinor);
        outBw.Write((uint)f.Strings.Count);
        outBw.Write(strOff);
        outBw.Write(strSz);
        outBw.Write(objCnt);
        outBw.Write(objOff);
        outBw.Write(objSz);
        outBw.Write(f.RootId);
        outBw.Write(f.HeaderTail);
        outBw.Write(strBlob);
        outBw.Write(tblMs.ToArray());
        outBw.Write(payMs.ToArray());
        outBw.Flush();
        return outMs.ToArray();
    }

    public static void Write(I3R2File f, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllBytes(path, WriteBytes(f));
    }

    public static RoundTripResult VerifyRoundTrip(string path)
    {
        byte[] orig = File.ReadAllBytes(path);
        byte[] rebuilt = WriteBytes(ReadBytes(orig));
        return Apf3Codec.CompareBytes(Path.GetFileName(path), orig, rebuilt);
    }

    public static List<EmoteChrEntry> ListEmotes(I3R2File f)
    {
        var byId = f.ById();
        var list = new List<EmoteChrEntry>();
        foreach (var o in f.Objects)
        {
            if (o.TypeName != "i3AIContext") continue;
            var e = ParseEmoteContext(f, o, byId);
            if (e != null) list.Add(e);
        }
        return list;
    }

    public static EmoteChrEntry? FindEmote(I3R2File f, string emoteName)
    {
        string key = emoteName.Trim();
        return ListEmotes(f).FirstOrDefault(e =>
            e.Name.Equals(key, StringComparison.OrdinalIgnoreCase) ||
            e.Name.Replace("_", "").Equals(key.Replace("_", ""), StringComparison.OrdinalIgnoreCase));
    }

    private static EmoteChrEntry? ParseEmoteContext(I3R2File f, I3R2Object ctx, Dictionary<ulong, I3R2Object> byId)
    {
        if (ctx.Payload.Length < 10) return null;
        int nlen = ctx.Payload[0];
        string name = Encoding.ASCII.GetString(ctx.Payload, 1, nlen);
        int gpos = FindAscii(ctx.Payload, "GND1");
        int apos = FindAscii(ctx.Payload, "AIC1");
        if (gpos < 0 || apos < 0) return null;

        uint parentId = BitConverter.ToUInt32(ctx.Payload, gpos + 12);
        uint aiId = BitConverter.ToUInt32(ctx.Payload, apos + 8);
        if (parentId != 4) return null; // children of root "Emote" (id=4)

        if (!byId.TryGetValue(aiId, out var aiObj)) return null;
        int drvPos = FindAscii(aiObj.Payload, "AIDriver");
        if (drvPos < 8) return null;
        uint stId = BitConverter.ToUInt32(aiObj.Payload, drvPos - 4);
        if (!byId.TryGetValue(stId, out var stObj)) return null;

        int aisPos = FindAscii(stObj.Payload, "AIS1");
        if (aisPos < 0) return null;
        int r = aisPos + 4;
        uint animRef = BitConverter.ToUInt32(stObj.Payload, r + 12);
        float animScale = BitConverter.ToSingle(stObj.Payload, r + 20);
        float stateDur = BitConverter.ToSingle(stObj.Payload, r + 40);
        uint tsId = BitConverter.ToUInt32(stObj.Payload, r + 52);
        uint alen = BitConverter.ToUInt32(stObj.Payload, r + 60);
        string animPath = Encoding.ASCII.GetString(stObj.Payload, r + 116, (int)alen);

        var entry = new EmoteChrEntry
        {
            Name = name,
            CtxId = ctx.ObjId,
            AiId = aiId,
            StateId = stId,
            AnimRef = animRef,
            AnimScale = animScale,
            StateDuration = stateDur,
            AnimPath = animPath,
            TimeSeqId = tsId
        };

        if (byId.TryGetValue(tsId, out var tsObj))
        {
            int infPos = FindAscii(tsObj.Payload, "INF2");
            if (infPos >= 0 && infPos + 20 <= tsObj.Payload.Length)
            {
                uint evCnt = BitConverter.ToUInt32(tsObj.Payload, infPos + 16);
                for (int k = 0; k < evCnt; k++)
                {
                    uint tsiId = BitConverter.ToUInt32(tsObj.Payload, infPos + 20 + k * 4);
                    if (!byId.TryGetValue(tsiId, out var tsiObj)) continue;
                    float tStart = BitConverter.ToSingle(tsiObj.Payload, 0);
                    float tDur = BitConverter.ToSingle(tsiObj.Payload, 4);
                    uint nref = BitConverter.ToUInt32(tsiObj.Payload, 12);
                    var ev = new EmoteTimeEventInfo
                    {
                        TsiId = tsiId,
                        StartTime = tStart,
                        Duration = tDur,
                        TargetRef = nref
                    };
                    if ((nref & 0x80000000U) != 0)
                    {
                        int sidx = (int)((nref >> 16) & 0x7FFFU);
                        ev.Kind = "prop";
                        ev.Path = sidx < f.Strings.Count ? f.Strings[sidx] : "";
                    }
                    else if (byId.TryGetValue(nref, out var nobj))
                    {
                        int nnlen = nobj.Payload[0];
                        ev.NodeName = Encoding.ASCII.GetString(nobj.Payload, 1, nnlen);
                        ev.Kind = nobj.TypeName == "i3SoundNode" ? "sound" : nobj.TypeName;
                        if (nobj.TypeName == "i3SoundNode")
                        {
                            int spos = FindAscii(nobj.Payload, "SND1");
                            if (spos >= 0)
                            {
                                uint spiId = BitConverter.ToUInt32(nobj.Payload, spos + 4);
                                ev.SpiId = spiId;
                                if (byId.TryGetValue(spiId, out var spiObj))
                                {
                                    uint sndRef = BitConverter.ToUInt32(spiObj.Payload, 16);
                                    ev.SoundRef = sndRef;
                                    int sidx = (int)((sndRef >> 16) & 0x7FFFU);
                                    ev.Path = sidx < f.Strings.Count ? f.Strings[sidx] : "";
                                }
                            }
                        }
                    }
                    entry.Events.Add(ev);
                }
            }
        }
        return entry;
    }

    public static EmoteChrEntry EditEmote(
        I3R2File f,
        string emoteName,
        float? stateDuration = null,
        string? animPath = null,
        string? soundPath = null,
        float? soundStart = null,
        float? soundDuration = null)
    {
        var info = FindEmote(f, emoteName) ?? throw new KeyNotFoundException($"Emote '{emoteName}' not found.");
        var byId = f.ById();
        var stObj = byId[info.StateId];

        float curDur = stateDuration ?? info.StateDuration;
        string curAnimPath = (animPath ?? info.AnimPath).Replace('\\', '/');
        ulong curAnimRef = info.AnimRef;

        if (animPath != null && curAnimPath != info.AnimPath && byId.TryGetValue(curAnimRef, out var oldAnimObj))
        {
            oldAnimObj.ExtPath = curAnimPath;
            int sidx = f.InternString(curAnimPath);
            ulong newRef = 0x80000000UL | (((ulong)sidx & 0x7FFFUL) << 16) | (oldAnimObj.ObjId & 0xFFFFUL);
            oldAnimObj.ObjId = newRef;
            curAnimRef = newRef;
        }

        byte[] newStPayload = BuildAiStatePayload((uint)curAnimRef, curDur, (uint)info.TimeSeqId, curAnimPath, info.AnimScale);
        stObj.Payload = newStPayload;
        stObj.ReportedSize = (ulong)newStPayload.Length;

        var soundEv = info.SoundEvent;
        if (soundEv != null)
        {
            var tsiObj = byId[soundEv.TsiId];
            float newStart = soundStart ?? soundEv.StartTime;
            float newSdur = soundDuration ?? soundEv.Duration;
            tsiObj.Payload = BuildTimeSeqInfoPayload(newStart, newSdur, (uint)soundEv.TargetRef);
            tsiObj.ReportedSize = (ulong)tsiObj.Payload.Length;

            if (!string.IsNullOrWhiteSpace(soundPath))
            {
                string normSp = soundPath.Replace('\\', '/');
                string wavBase = normSp.Contains('/') ? normSp[(normSp.LastIndexOf('/') + 1)..] : normSp;
                var spiObj = byId[soundEv.SpiId];
                var sndExt = byId[soundEv.SoundRef];
                sndExt.ExtPath = normSp;
                int sidx = f.InternString(normSp);
                ulong newSref = 0x80000000UL | (((ulong)sidx & 0x7FFFUL) << 16) | (sndExt.ObjId & 0xFFFFUL);
                sndExt.ObjId = newSref;

                byte[] spiBuf = (byte[])spiObj.Payload.Clone();
                BitConverter.GetBytes((uint)newSref).CopyTo(spiBuf, 16);
                spiObj.Payload = spiBuf;

                var snObj = byId[soundEv.TargetRef];
                var (rsz, snPayload) = BuildSoundNodePayload(wavBase, (uint)soundEv.SpiId);
                snObj.ReportedSize = rsz;
                snObj.Payload = snPayload;
            }
        }
        else if (!string.IsNullOrWhiteSpace(soundPath))
        {
            string normSp = soundPath.Replace('\\', '/');
            string wavBase = normSp.Contains('/') ? normSp[(normSp.LastIndexOf('/') + 1)..] : normSp;
            float newStart = soundStart ?? 0f;
            float newSdur = soundDuration ?? curDur;

            f.InternString("i3Sound");
            f.InternString("i3SoundPlayInfo");
            f.InternString("i3SoundNode");
            f.InternString("i3TimeSequenceInfo");

            ulong sndId = f.MakeExternalId(normSp);
            ushort lid = (ushort)((sndId & 0xFFFFUL) + 1);
            ulong spiId = lid++;
            ulong snId = lid++;
            ulong tsiId = lid;

            byte[] spiBuf = (byte[])Spi1Template.Clone();
            BitConverter.GetBytes((uint)sndId).CopyTo(spiBuf, 16);
            var (snRsz, snPayload) = BuildSoundNodePayload(wavBase, (uint)spiId);
            byte[] tsiPayload = BuildTimeSeqInfoPayload(newStart, newSdur, (uint)snId);

            var tsObj = byId[info.TimeSeqId];
            f.Objects.AddRange(new[]
            {
                new I3R2Object { TypeName = "i3Sound", ObjId = sndId, ReportedSize = 0, Payload = Array.Empty<byte>(), ExtPath = normSp },
                new I3R2Object { TypeName = "i3SoundPlayInfo", ObjId = spiId, ReportedSize = (ulong)spiBuf.Length, Payload = spiBuf },
                new I3R2Object { TypeName = "i3SoundNode", ObjId = snId, ReportedSize = snRsz, Payload = snPayload },
                new I3R2Object { TypeName = "i3TimeSequenceInfo", ObjId = tsiId, ReportedSize = (ulong)tsiPayload.Length, Payload = tsiPayload }
            });

            int infPos = FindAscii(tsObj.Payload, "INF2");
            uint evCnt = BitConverter.ToUInt32(tsObj.Payload, infPos + 16);
            var ids = new List<uint>();
            for (int k = 0; k < evCnt; k++) ids.Add(BitConverter.ToUInt32(tsObj.Payload, infPos + 20 + k * 4));
            ids.Add((uint)tsiId);
            tsObj.Payload = BuildTimeSeqPayload(ids);
            tsObj.ReportedSize = (ulong)tsObj.Payload.Length;
        }

        return FindEmote(f, emoteName)!;
    }

    public static EmoteChrEntry AddEmote(
        I3R2File f,
        string emoteName,
        string animPath,
        float duration,
        string? soundPath = null,
        float soundStart = 0f,
        float? soundDuration = null)
    {
        if (FindEmote(f, emoteName) != null)
            throw new InvalidOperationException($"Emote '{emoteName}' already exists in I3CHR.");

        string normAp = animPath.Replace('\\', '/');
        f.InternString("i3AIState");
        f.InternString("i3Animation");
        f.InternString("i3TimeSequence");
        f.InternString("i3AI");
        f.InternString("i3AIContext");
        f.InternString(emoteName);

        ushort lid = f.NextLowId();
        ulong stId = lid++;
        ulong animId = f.MakeExternalId(normAp, lid++);

        var extraObjs = new List<I3R2Object>();
        var tsiIds = new List<uint>();

        if (!string.IsNullOrWhiteSpace(soundPath))
        {
            string normSp = soundPath.Replace('\\', '/');
            string wavBase = normSp.Contains('/') ? normSp[(normSp.LastIndexOf('/') + 1)..] : normSp;
            f.InternString("i3Sound");
            f.InternString("i3SoundPlayInfo");
            f.InternString("i3SoundNode");
            f.InternString("i3TimeSequenceInfo");

            ulong sndId = f.MakeExternalId(normSp, lid++);
            ulong spiId = lid++;
            ulong snId = lid++;
            ulong tsiId = lid++;

            byte[] spiBuf = (byte[])Spi1Template.Clone();
            BitConverter.GetBytes((uint)sndId).CopyTo(spiBuf, 16);
            var (snRsz, snPayload) = BuildSoundNodePayload(wavBase, (uint)spiId);
            byte[] tsiPayload = BuildTimeSeqInfoPayload(soundStart, soundDuration ?? duration, (uint)snId);

            extraObjs.Add(new I3R2Object { TypeName = "i3Sound", ObjId = sndId, ReportedSize = 0, Payload = Array.Empty<byte>(), ExtPath = normSp });
            extraObjs.Add(new I3R2Object { TypeName = "i3SoundPlayInfo", ObjId = spiId, ReportedSize = (ulong)spiBuf.Length, Payload = spiBuf });
            extraObjs.Add(new I3R2Object { TypeName = "i3SoundNode", ObjId = snId, ReportedSize = snRsz, Payload = snPayload });
            extraObjs.Add(new I3R2Object { TypeName = "i3TimeSequenceInfo", ObjId = tsiId, ReportedSize = (ulong)tsiPayload.Length, Payload = tsiPayload });
            tsiIds.Add((uint)tsiId);
        }

        ulong tsId = lid++;
        ulong aiId = lid++;
        ulong ctxId = lid;

        byte[] stPayload = BuildAiStatePayload((uint)animId, duration, (uint)tsId, normAp, 1f);
        byte[] tsPayload = BuildTimeSeqPayload(tsiIds);
        byte[] aiPayload = BuildAiPayload(emoteName, (uint)stId);
        var (ctxRsz, ctxPayload) = BuildAiContextPayload(emoteName, (uint)aiId, 4);

        f.Objects.Add(new I3R2Object { TypeName = "i3AIState", ObjId = stId, ReportedSize = (ulong)stPayload.Length, Payload = stPayload });
        f.Objects.Add(new I3R2Object { TypeName = "i3Animation", ObjId = animId, ReportedSize = 0, Payload = Array.Empty<byte>(), ExtPath = normAp });
        f.Objects.AddRange(extraObjs);
        f.Objects.Add(new I3R2Object { TypeName = "i3TimeSequence", ObjId = tsId, ReportedSize = (ulong)tsPayload.Length, Payload = tsPayload });
        f.Objects.Add(new I3R2Object { TypeName = "i3AI", ObjId = aiId, ReportedSize = (ulong)aiPayload.Length, Payload = aiPayload });
        f.Objects.Add(new I3R2Object { TypeName = "i3AIContext", ObjId = ctxId, ReportedSize = ctxRsz, Payload = ctxPayload });

        return FindEmote(f, emoteName)!;
    }

    private static (ulong reportedSize, byte[] payload) BuildSoundNodePayload(string wavBasename, uint spiId)
    {
        byte[] nb = Encoding.ASCII.GetBytes(wavBasename);
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write((byte)nb.Length);
        bw.Write(nb);
        bw.Write(Encoding.ASCII.GetBytes("INF2"));
        bw.Write((byte)0x01);
        bw.Write((byte)0x02);
        bw.Write(new byte[10]);
        ulong rsz = (ulong)ms.Position;
        bw.Write(Encoding.ASCII.GetBytes("SND1"));
        bw.Write(spiId);
        bw.Write(new byte[44]);
        bw.Flush();
        return (rsz, ms.ToArray());
    }

    private static byte[] BuildAiStatePayload(uint animRef, float duration, uint tsId, string animPath, float animScale)
    {
        byte[] stName = Encoding.ASCII.GetBytes("Emote");
        byte[] pb = Encoding.ASCII.GetBytes(animPath);
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write((byte)stName.Length);
        bw.Write(stName);
        bw.Write(Encoding.ASCII.GetBytes("AIS1"));
        bw.Write(0x00010000u); bw.Write(0u); bw.Write(0u);
        bw.Write(animRef); bw.Write(0u); bw.Write(animScale); bw.Write(0u); bw.Write(0u);
        bw.Write(0xFFFFFFFFu); bw.Write(0xFFFFFFFFu); bw.Write(duration); bw.Write(0u); bw.Write(0u);
        bw.Write(tsId); bw.Write(0u); bw.Write((uint)pb.Length);
        bw.Write(new byte[52]);
        bw.Write(pb);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildTimeSeqPayload(List<uint> tsiIds)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write((byte)0);
        bw.Write(Encoding.ASCII.GetBytes("INF2"));
        bw.Write(new byte[12]);
        bw.Write((uint)tsiIds.Count);
        foreach (uint id in tsiIds) bw.Write(id);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildTimeSeqInfoPayload(float startTime, float duration, uint targetRef)
    {
        using var ms = new MemoryStream(24);
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write(startTime);
        bw.Write(duration);
        bw.Write(0u);
        bw.Write(targetRef);
        bw.Write(0u);
        bw.Write(0u);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildAiPayload(string aiName, uint stateId)
    {
        byte[] nb = Encoding.ASCII.GetBytes(aiName);
        byte[] drv = Encoding.ASCII.GetBytes("AIDriverCharaWhole");
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write((byte)nb.Length);
        bw.Write(nb);
        bw.Write(Encoding.ASCII.GetBytes("AI_0"));
        bw.Write(0u); bw.Write(0u); bw.Write((uint)drv.Length);
        bw.Write(new byte[20]);
        bw.Write(1u); bw.Write(stateId);
        bw.Write(drv);
        bw.Flush();
        return ms.ToArray();
    }

    private static (ulong reportedSize, byte[] payload) BuildAiContextPayload(string ctxName, uint aiId, uint parentId)
    {
        byte[] nb = Encoding.ASCII.GetBytes(ctxName);
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write((byte)nb.Length);
        bw.Write(nb);
        bw.Write(Encoding.ASCII.GetBytes("GND1"));
        bw.Write(0u); bw.Write(0x12u); bw.Write(parentId);
        bw.Write(new byte[16]);
        bw.Write(Encoding.ASCII.GetBytes("AIC1"));
        bw.Write(0x12u); bw.Write(aiId);
        bw.Write(new byte[44]);
        bw.Flush();
        return (88UL, ms.ToArray());
    }

    internal static int FindAscii(byte[] haystack, string needle)
    {
        byte[] pat = Encoding.ASCII.GetBytes(needle);
        for (int i = 0; i <= haystack.Length - pat.Length; i++)
        {
            bool ok = true;
            for (int j = 0; j < pat.Length; j++)
            {
                if (haystack[i + j] != pat[j]) { ok = false; break; }
            }
            if (ok) return i;
        }
        return -1;
    }
}
