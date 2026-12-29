using System.IO;
using System.Numerics;
using System.Text;

namespace PBEmoteStudio.Core;

public sealed class I3EffectEmitter
{
    public string Name { get; set; } = string.Empty;
    public float StartTime { get; set; }
    public float Duration { get; set; }
    public string TexturePath { get; set; } = string.Empty;
    public float EmitterDuration { get; set; } = 1.0f;
    public float Life { get; set; } = 1.0f;
    public float EmitInterval { get; set; }
    public uint EmitCount { get; set; } = 1;
    public uint MaxCount { get; set; } = 1;
    public uint InitialCount { get; set; } = 1;
    public Vector3 EmitPosPbYUp { get; set; }
    public Vector3 EmitDirPbYUp { get; set; } = Vector3.UnitY;
    public Vector3 EmitVol { get; set; }
    public float VelMag { get; set; } = 0.30f;
    public byte ColorR { get; set; } = 255;
    public byte ColorG { get; set; } = 90;
    public byte ColorB { get; set; } = 175;
    public float BaseSize { get; set; } = 0.15f;
    public float[] ScaleCurve { get; set; } = new[] { 2.0f, 3.0f, 2.2f, 1.0f };
    public float[] AlphaCurve { get; set; } = new[] { 0f, 255f, 230f, 0f };
}

public sealed class I3EffectScene
{
    public string SourcePath { get; set; } = string.Empty;
    public bool HasValidSgi1Header { get; set; }
    public uint RootId { get; set; }
    public uint TimeSequenceId { get; set; }
    public int ObjectCount { get; set; }
    public List<I3EffectEmitter> Emitters { get; } = new();

    public float EventOffsetStart { get; set; }
    public float EventDuration { get; set; }
}

/// <summary>
/// Parser, SGI1 validator, and template-based builder for Point Blank 3.123/3.126 .i3s particle effects
/// (i3SceneGraphInfo SGI1 -> i3TimeSequence -> i3TimeSequenceInfo -> i3Particle PTC3 -> i3ParticleInfo PIV2).
/// </summary>
public static class I3EffectCodec
{
    public static I3EffectScene ParseEffectI3s(byte[] i3sBytes, string sourcePath = "")
    {
        var f = I3ChrCodec.ReadBytes(i3sBytes);
        var byId = f.ById();
        var scene = new I3EffectScene
        {
            SourcePath = sourcePath,
            RootId = f.RootId,
            ObjectCount = f.Objects.Count
        };

        if (!byId.TryGetValue(f.RootId, out var rootObj) || rootObj.TypeName != "i3SceneGraphInfo")
            return scene;

        // Authentic Point Blank i3SceneGraphInfo layout (e.g. Emote_Air_Kiss_Heart.i3s, 41 bytes):
        //   byte   nameLen (0x00 for unnamed root)
        //   byte[] name (ASCII, nameLen bytes)
        //   char[4] "SGI1"
        //   uint32 unk0, unk1, unk2 (12 bytes)
        //   uint32 instanceSgId (at sgiPos + 16)
        //   byte[20] tail
        int sgiPos = I3ChrCodec.FindAscii(rootObj.Payload, "SGI1");
        if (sgiPos < 1 || sgiPos + 20 > rootObj.Payload.Length)
        {
            scene.HasValidSgi1Header = false;
            return scene;
        }

        scene.HasValidSgi1Header = true;
        uint instSgId = BitConverter.ToUInt32(rootObj.Payload, sgiPos + 16);
        scene.TimeSequenceId = instSgId;

        if (!byId.TryGetValue(instSgId, out var tseqObj) || tseqObj.TypeName != "i3TimeSequence")
            return scene;

        int infPos = I3ChrCodec.FindAscii(tseqObj.Payload, "INF2");
        if (infPos < 0 || infPos + 20 > tseqObj.Payload.Length)
            return scene;

        uint count = BitConverter.ToUInt32(tseqObj.Payload, infPos + 16);
        for (int i = 0; i < count; i++)
        {
            int off = infPos + 20 + i * 4;
            if (off + 4 > tseqObj.Payload.Length) break;
            uint tsiId = BitConverter.ToUInt32(tseqObj.Payload, off);
            if (!byId.TryGetValue(tsiId, out var tsiObj) || tsiObj.Payload.Length < 16) continue;

            float startTime = BitConverter.ToSingle(tsiObj.Payload, 0);
            float duration = BitConverter.ToSingle(tsiObj.Payload, 4);
            uint targetRef = BitConverter.ToUInt32(tsiObj.Payload, 12);

            if (!byId.TryGetValue(targetRef, out var ptcObj) || ptcObj.TypeName != "i3Particle") continue;

            int nlen = ptcObj.Payload.Length > 0 ? ptcObj.Payload[0] : 0;
            string pname = (nlen > 0 && 1 + nlen <= ptcObj.Payload.Length)
                ? Encoding.ASCII.GetString(ptcObj.Payload, 1, nlen)
                : $"Particle_{i + 1}";

            int ptcPos = I3ChrCodec.FindAscii(ptcObj.Payload, "PTC3");
            if (ptcPos < 0 || ptcPos + 20 > ptcObj.Payload.Length) continue;

            uint pivId = BitConverter.ToUInt32(ptcObj.Payload, ptcPos + 4);
            uint texRef = BitConverter.ToUInt32(ptcObj.Payload, ptcPos + 8);

            string texPath = "";
            if ((texRef & 0x80000000U) != 0)
            {
                int sidx = (int)((texRef >> 16) & 0x7FFFU);
                if (sidx >= 0 && sidx < f.Strings.Count) texPath = f.Strings[sidx];
            }

            var emitter = new I3EffectEmitter
            {
                Name = pname,
                StartTime = startTime,
                Duration = duration,
                TexturePath = texPath
            };

            if (byId.TryGetValue(pivId, out var pivObj) && pivObj.Payload.Length >= 0x144 &&
                Encoding.ASCII.GetString(pivObj.Payload, 0, 4) == "PIV2")
            {
                byte[] piv = pivObj.Payload;
                // Authentic i3Engine i3ParticleInfo (PIV2) header layout:
                //   +0x008 = Emitter Duration (m_LifeTime)
                //   +0x00C = Individual Particle Life (m_ObjectLifeTime)
                //   +0x010 = EmitInterval
                //   +0x014 = EmitIntervalVar
                //   +0x018 = EmitCount, +0x01C = MaxCount (pool), +0x020 = InitialCount
                emitter.EmitterDuration = BitConverter.ToSingle(piv, 0x008);
                emitter.Life = BitConverter.ToSingle(piv, 0x00C);
                if (emitter.Life <= 0.001f) emitter.Life = emitter.EmitterDuration;
                emitter.EmitInterval = BitConverter.ToSingle(piv, 0x010);
                emitter.EmitCount = BitConverter.ToUInt32(piv, 0x018);
                emitter.MaxCount = BitConverter.ToUInt32(piv, 0x01C);
                emitter.InitialCount = BitConverter.ToUInt32(piv, 0x020);
                emitter.EmitPosPbYUp = new Vector3(
                    BitConverter.ToSingle(piv, 0x034),
                    BitConverter.ToSingle(piv, 0x038),
                    BitConverter.ToSingle(piv, 0x03C));
                emitter.EmitDirPbYUp = new Vector3(
                    BitConverter.ToSingle(piv, 0x040),
                    BitConverter.ToSingle(piv, 0x044),
                    BitConverter.ToSingle(piv, 0x048));
                emitter.EmitVol = new Vector3(
                    BitConverter.ToSingle(piv, 0x060),
                    BitConverter.ToSingle(piv, 0x064),
                    BitConverter.ToSingle(piv, 0x068));
                emitter.BaseSize = BitConverter.ToSingle(piv, 0x0D0);
                if (emitter.BaseSize <= 0.001f) emitter.BaseSize = 0.12f;

                uint ktScale = BitConverter.ToUInt32(piv, 0x0A4);
                uint ktVel = BitConverter.ToUInt32(piv, 0x0F0);
                uint ktR = BitConverter.ToUInt32(piv, 0x134);
                uint ktG = BitConverter.ToUInt32(piv, 0x138);
                uint ktB = BitConverter.ToUInt32(piv, 0x13C);
                uint ktA = BitConverter.ToUInt32(piv, 0x140);

                var sc = ReadKeyframeValues(byId, ktScale);
                if (sc.Length > 0) emitter.ScaleCurve = sc;
                var vl = ReadKeyframeValues(byId, ktVel);
                if (vl.Length > 0) emitter.VelMag = vl[0];
                var rVals = ReadKeyframeValues(byId, ktR);
                var gVals = ReadKeyframeValues(byId, ktG);
                var bVals = ReadKeyframeValues(byId, ktB);
                var aVals = ReadKeyframeValues(byId, ktA);
                if (rVals.Length > 0) emitter.ColorR = (byte)Math.Clamp(rVals[0], 0f, 255f);
                if (gVals.Length > 0) emitter.ColorG = (byte)Math.Clamp(gVals[0], 0f, 255f);
                if (bVals.Length > 0) emitter.ColorB = (byte)Math.Clamp(bVals[0], 0f, 255f);
                if (aVals.Length > 0) emitter.AlphaCurve = aVals;
            }

            scene.Emitters.Add(emitter);
        }

        return scene;
    }

    private static float[] ReadKeyframeValues(Dictionary<ulong, I3R2Object> byId, uint id)
    {
        if (id == 0 || !byId.TryGetValue(id, out var obj) || obj.Payload.Length < 12)
            return Array.Empty<float>();
        uint cnt = BitConverter.ToUInt32(obj.Payload, 0);
        if (cnt == 0 || 12 + cnt * 4 > obj.Payload.Length)
            return Array.Empty<float>();
        var vals = new float[cnt];
        for (int i = 0; i < cnt; i++)
            vals[i] = BitConverter.ToSingle(obj.Payload, 12 + i * 4);
        return vals;
    }

    /// <summary>
    /// Builds a verified single-heart test .i3s (Phase 4 pipeline proof) cloned strictly from the
    /// authentic vanilla Emote_Air_Kiss_Heart.i3s (valid SGI1 header + PIV2 + PTC3 + TSQ1 + i3TimeSequenceInfo).
    /// </summary>
    public static byte[] BuildSingleHeartTestI3s(
        byte[] airKissTemplateI3s,
        float startTime = 5.00f,
        float duration = 1.20f,
        Vector3? emitPosPbYUp = null)
    {
        var tpl = I3ChrCodec.ReadBytes(airKissTemplateI3s);
        var tplById = tpl.ById();

        // Clone proven single-heart emitter template (0x14 PIV2 + 0x17 PTC3) from Emote_Air_Kiss_Heart.i3s
        var pivTplObj = tplById[0x14];
        var ptcTplObj = tplById[0x17];
        int ptc3Off = I3ChrCodec.FindAscii(ptcTplObj.Payload, "PTC3");
        if (ptc3Off < 0)
            throw new InvalidDataException("Air_Kiss template missing PTC3 chunk.");
        byte[] ptc3Tail = ptcTplObj.Payload[(ptc3Off + 20)..];

        var f = new I3R2File
        {
            VerMajor = tpl.VerMajor,
            VerMinor = tpl.VerMinor,
            HeaderTail = (byte[])tpl.HeaderTail.Clone(),
            StringTrailingCrLf = tpl.StringTrailingCrLf
        };

        ulong AddObj(string typeName, byte[] payload, string? extPath = null)
        {
            f.InternString(typeName);
            ushort lid = f.NextLowId();
            ulong oid = extPath != null ? f.MakeExternalId(extPath, lid) : lid;
            f.Objects.Add(new I3R2Object
            {
                TypeName = typeName,
                ObjId = oid,
                ReportedSize = (ulong)payload.Length,
                Payload = payload,
                ExtPath = extPath
            });
            return oid;
        }

        // 1. Keyframe tables for 1 smooth pink heart rising from chest-heart hands
        ulong ktScale = AddObj("i3KeyframeTable", PackKeyframeTable(
            new[] { 0.22f, 0.42f, 0.52f, 0.56f, 0.54f, 0.48f, 0.40f, 0.30f, 0.18f, 0.06f }, null));
        ulong ktVel = AddObj("i3KeyframeTable", PackKeyframeTable(
            Enumerable.Repeat(0.28f, 10).ToArray(), null));
        ulong ktR = AddObj("i3KeyframeTable", PackKeyframeTable(new[] { 255f, 255f }, new[] { 0f, 1f }));
        ulong ktG = AddObj("i3KeyframeTable", PackKeyframeTable(new[] { 85f, 145f }, new[] { 0f, 1f }));
        ulong ktB = AddObj("i3KeyframeTable", PackKeyframeTable(new[] { 175f, 210f }, new[] { 0f, 1f }));
        ulong ktA = AddObj("i3KeyframeTable", PackKeyframeTable(new[] { 0f, 255f, 235f, 0f }, new[] { 0f, 0.14f, 0.72f, 1f }));
        ulong ktRot = AddObj("i3KeyframeTable", PackKeyframeTable(
            new[] { 0.0f, 0.08f, 0.14f, 0.10f, 0.0f, -0.08f, -0.12f, -0.06f, 0.0f, 0.04f }, null));

        // 2. Clone PIV2 (384 B) and configure strictly 1 pink heart at chest heart hands (PB Y-Up)
        byte[] piv = (byte[])pivTplObj.Payload.Clone();
        Vector3 pos = emitPosPbYUp ?? new Vector3(0.09f, 1.38f, 0.46f);
        BitConverter.GetBytes(duration).CopyTo(piv, 0x008); // +0x008 = Emitter Duration
        BitConverter.GetBytes(MathF.Min(1.10f, duration)).CopyTo(piv, 0x00C); // +0x00C = Particle Life
        BitConverter.GetBytes(0.00f).CopyTo(piv, 0x010); // EmitInterval = 0.0s (single burst)
        BitConverter.GetBytes(0.00f).CopyTo(piv, 0x014); // EmitIntervalVar = 0.0s
        BitConverter.GetBytes(1u).CopyTo(piv, 0x018);    // EmitCount = 1
        BitConverter.GetBytes(2u).CopyTo(piv, 0x01C);    // MaxCount = 2 (pool)
        BitConverter.GetBytes(1u).CopyTo(piv, 0x020);    // InitialCount = 1
        BitConverter.GetBytes(pos.X).CopyTo(piv, 0x034); // EmitPos X (right)
        BitConverter.GetBytes(pos.Y).CopyTo(piv, 0x038); // EmitPos Y (up)
        BitConverter.GetBytes(pos.Z).CopyTo(piv, 0x03C); // EmitPos Z (forward)
        BitConverter.GetBytes(0.0f).CopyTo(piv, 0x040);  // EmitDir X
        BitConverter.GetBytes(1.0f).CopyTo(piv, 0x044);  // EmitDir Y (float up!)
        BitConverter.GetBytes(0.0f).CopyTo(piv, 0x048);  // EmitDir Z
        BitConverter.GetBytes(0.01f).CopyTo(piv, 0x060); // EmitVol X
        BitConverter.GetBytes(0.01f).CopyTo(piv, 0x064); // EmitVol Y
        BitConverter.GetBytes(0.01f).CopyTo(piv, 0x068); // EmitVol Z
        BitConverter.GetBytes(0.01f).CopyTo(piv, 0x06C); // EmitVol W
        BitConverter.GetBytes((uint)ktScale).CopyTo(piv, 0x0A4);
        BitConverter.GetBytes((uint)ktVel).CopyTo(piv, 0x0F0);
        BitConverter.GetBytes((uint)ktRot).CopyTo(piv, 0x118);
        BitConverter.GetBytes((uint)ktR).CopyTo(piv, 0x134);
        BitConverter.GetBytes((uint)ktG).CopyTo(piv, 0x138);
        BitConverter.GetBytes((uint)ktB).CopyTo(piv, 0x13C);
        BitConverter.GetBytes((uint)ktA).CopyTo(piv, 0x140);

        ulong idPiv = AddObj("i3ParticleInfo", piv);
        ulong idTex = AddObj("i3Texture", Array.Empty<byte>(), extPath: "Effect/Exp_V_Heart01.i3i");
        ulong idTsq = AddObj("i3TextureSequence", PackTsq1((uint)idTex, 64f, 64f, 1, 0.10f));

        // 3. i3Particle node ("Cupid_ChestHeart_1Test")
        byte[] ptcPayload = PackParticle("Cupid_ChestHeart_1Test", (uint)idPiv, (uint)idTex, (uint)idTsq, ptc3Tail);
        ulong idPtc = AddObj("i3Particle", ptcPayload);

        // 4. i3TimeSequenceInfo (Start = 5.00s, Duration = 1.20s) -> i3TimeSequence
        ulong idTsi = AddObj("i3TimeSequenceInfo", PackTimeSeqInfo(startTime, duration, (uint)idPtc));
        ulong idTseq = AddObj("i3TimeSequence", PackTimeSeq(new[] { (uint)idTsi }));

        // 5. Root i3SceneGraphInfo with AUTHENTIC SGI1 header (41 bytes, matching Emote_Air_Kiss_Heart.i3s!)
        ulong idSgi = AddObj("i3SceneGraphInfo", PackSgi1((uint)idTseq));
        f.RootId = (uint)idSgi;

        byte[] outBytes = I3ChrCodec.WriteBytes(f);
        // Self round-trip + SGI1 verification
        byte[] rtBytes = I3ChrCodec.WriteBytes(I3ChrCodec.ReadBytes(outBytes));
        if (!outBytes.AsSpan().SequenceEqual(rtBytes))
            throw new InvalidDataException("Built .i3s failed byte-exact round-trip verification!");

        var parsed = ParseEffectI3s(outBytes, "Effect/H/Emote_Cupid_Dance_FX.i3s");
        if (!parsed.HasValidSgi1Header || parsed.Emitters.Count != 1)
            throw new InvalidDataException("Built .i3s failed SGI1 structure verification!");

        return outBytes;
    }

    public sealed record CupidEmitterSpec(
        string Name,
        float StartTime,
        float Duration,
        float Life,
        float EmitInterval,
        uint EmitCount,
        uint MaxCount,
        Vector3 EmitPosPbYUp,
        Vector3 EmitVol,
        float VelMag,
        float BaseSize,
        byte R0, byte G0, byte B0,
        byte R1, byte G1, byte B1,
        float[] ScaleCurve,
        string TexturePath,
        float TsqWidth = 0f,
        float TsqHeight = 0f,
        uint TsqCount = 0,
        bool TsqRandom = false,
        Vector3? EmitDirPbYUp = null
    );

    /// <summary>
    /// Builds the complete Phase 5 33-emitter Cupid Dance Love FX .i3s (strictly within PB's
    /// proven vanilla limit of 44 i3TimeSequenceInfo nodes in H/Roulette_Homerun.i3s).
    /// Scale curves & +0xD0 BaseSize match/exceed vanilla Emote_Air_Kiss_Heart.i3s (Scale peak 3.10 * 0.15),
    /// positions track v3_fx_cues.json root motion, and every particle ends cleanly before 19.00s.
    /// </summary>
    public static byte[] BuildFullCupidLoveFxI3s(byte[] airKissTemplateI3s)
    {
        var tpl = I3ChrCodec.ReadBytes(airKissTemplateI3s);
        var tplById = tpl.ById();

        // Clone proven floating-heart emitter (0x20 PIV2 + 0x23 PTC3) from Emote_Air_Kiss_Heart.i3s
        var pivTplObj = tplById[0x20];
        var ptcTplObj = tplById[0x23];
        int ptc3Off = I3ChrCodec.FindAscii(ptcTplObj.Payload, "PTC3");
        if (ptc3Off < 0)
            throw new InvalidDataException("Air_Kiss template missing PTC3 chunk.");
        byte[] ptc3Tail = ptcTplObj.Payload[(ptc3Off + 20)..];

        // Vanilla-calibrated scale curves (Air_Kiss uses [3.10, 2.43, 2.14, 2.11, 2.09, 2.04, 1.99...])
        float[] sHero  = { 1.40f, 3.15f, 3.60f, 3.45f, 3.10f, 2.70f, 2.25f, 1.70f, 1.05f, 0.35f };
        float[] sMed   = { 1.10f, 2.25f, 2.65f, 2.55f, 2.30f, 2.00f, 1.65f, 1.25f, 0.78f, 0.25f };
        float[] sSmall = { 0.85f, 1.75f, 2.05f, 1.95f, 1.75f, 1.50f, 1.20f, 0.90f, 0.55f, 0.18f };
        float[] sPop   = { 1.20f, 2.55f, 2.85f, 2.60f, 2.20f, 1.80f, 1.40f, 1.00f, 0.60f, 0.20f };
        float[] sArw   = { 3.20f, 4.60f, 4.80f, 4.60f, 4.20f, 3.60f, 2.80f, 2.00f, 1.20f, 0.40f };
        float[] sRing  = { 1.50f, 2.60f, 3.10f, 3.00f, 2.70f, 2.30f, 1.85f, 1.35f, 0.80f, 0.25f };
        float[] sSpk   = { 0.65f, 1.85f, 2.15f, 1.40f, 2.05f, 1.35f, 1.85f, 1.20f, 0.70f, 0.20f };

        var specs = new List<CupidEmitterSpec>
        {
            // === 1. DETIK 4.6-6.5s: CHEST HEART & DIAGONAL HEART (Burst 10-14+ hati besar/sedang/kecil, life 1.3-1.65s) ===
            new("Cupid_01_ChestHero",   4.65f, 1.80f, 1.65f, 0.00f, 2, 2,
                new(0.11f, 1.38f, 0.50f), new(0.05f, 0.04f, 0.04f), 0.34f, 0.15f,
                255, 55, 145, 255, 160, 215, sHero,
                "Effect/Exp_V_Heart01.i3i", 64f, 64f, 1, false),
            new("Cupid_02_ChestBurstL", 4.85f, 1.60f, 1.45f, 0.22f, 2, 4,
                new(-0.18f, 1.42f, 0.54f), new(0.16f, 0.14f, 0.08f), 0.44f, 0.12f,
                255, 95, 185, 255, 200, 232, sMed,
                "Effect/Heart_White_2Seqs.i3i", 64f, 64f, 2, true),
            new("Cupid_03_ChestBurstR", 4.85f, 1.60f, 1.45f, 0.22f, 2, 4,
                new(0.38f, 1.42f, 0.54f), new(0.16f, 0.14f, 0.08f), 0.44f, 0.12f,
                255, 85, 175, 255, 190, 228, sMed,
                "Effect/Heart_White_2Seqs.i3i", 64f, 64f, 2, true),
            new("Cupid_04_ChestMidPop", 5.05f, 1.50f, 1.40f, 0.00f, 2, 2,
                new(0.11f, 1.50f, 0.58f), new(0.08f, 0.06f, 0.05f), 0.38f, 0.14f,
                255, 70, 160, 255, 180, 225, sHero,
                "Effect/Fir_PinkyPig_Heart.i3i"),
            new("Cupid_05_DiagHero",    5.55f, 1.65f, 1.50f, 0.00f, 2, 2,
                new(-0.12f, 1.33f, 0.52f), new(0.08f, 0.08f, 0.05f), 0.36f, 0.15f,
                255, 60, 155, 255, 170, 220, sHero,
                "Effect/Exp_V_Heart01.i3i", 64f, 64f, 1, false),
            new("Cupid_06_DiagScatter", 5.70f, 1.45f, 1.30f, 0.20f, 2, 5,
                new(-0.12f, 1.40f, 0.55f), new(0.30f, 0.20f, 0.10f), 0.46f, 0.11f,
                255, 105, 190, 255, 210, 238, sSmall,
                "Effect/Heart.i3i"),

            // === 2. DETIK 6.5-8.5s: OPEN PALMS POP, LOWER HEART & SELF-HUG (bertahap ikut beat) ===
            new("Cupid_07_PopPalmL",    6.40f, 1.25f, 1.15f, 0.18f, 2, 4,
                new(-0.36f, 1.48f, 0.44f), new(0.10f, 0.08f, 0.06f), 0.46f, 0.12f,
                255, 110, 198, 255, 215, 240, sPop,
                "Effect/Heart_White_2Seqs.i3i", 64f, 64f, 2, true),
            new("Cupid_08_PopPalmR",    6.40f, 1.25f, 1.15f, 0.18f, 2, 4,
                new(0.14f, 1.48f, 0.46f), new(0.10f, 0.08f, 0.06f), 0.46f, 0.12f,
                255, 110, 198, 255, 215, 240, sPop,
                "Effect/Heart_White_2Seqs.i3i", 64f, 64f, 2, true),
            new("Cupid_09_PopSparkles", 6.48f, 1.50f, 0.85f, 0.20f, 2, 5,
                new(-0.12f, 1.50f, 0.48f), new(0.36f, 0.20f, 0.12f), 0.34f, 0.11f,
                255, 225, 248, 255, 170, 225, sSpk,
                "Effect/blurred sharp star.i3i"),
            new("Cupid_10_LowerHeart",  7.00f, 1.55f, 1.40f, 0.24f, 2, 4,
                new(0.05f, 1.15f, 0.62f), new(0.14f, 0.10f, 0.08f), 0.38f, 0.14f,
                255, 70, 155, 255, 165, 215, sMed,
                "Effect/Exp_V_Heart01.i3i", 64f, 64f, 1, false),
            new("Cupid_11_HugBeatL",    7.65f, 1.20f, 1.10f, 0.00f, 2, 2,
                new(-0.12f, 1.38f, 0.42f), new(0.16f, 0.12f, 0.08f), 0.34f, 0.11f,
                255, 100, 185, 255, 195, 230, sSmall,
                "Effect/Heart.i3i"),
            new("Cupid_12_HugBeatR",    8.15f, 1.30f, 1.15f, 0.24f, 2, 4,
                new(0.26f, 1.44f, 0.28f), new(0.18f, 0.14f, 0.10f), 0.36f, 0.11f,
                255, 130, 210, 255, 225, 245, sMed,
                "Effect/X-MAS2023_small_Star_N_Heart.i3i"),

            // === 3. DETIK 8.5-11.0s: SELF-HUG SWAY -> CUTE PAWS & HAND TRAILS ===
            new("Cupid_13_HugTop",      8.65f, 1.25f, 1.15f, 0.26f, 1, 3,
                new(0.24f, 1.52f, 0.26f), new(0.20f, 0.10f, 0.08f), 0.36f, 0.12f,
                255, 95, 180, 255, 200, 235, sMed,
                "Effect/Heart_White_2Seqs.i3i", 64f, 64f, 2, true),
            new("Cupid_14_PawsL",       9.45f, 1.35f, 1.20f, 0.20f, 2, 4,
                new(-0.03f, 1.46f, 0.54f), new(0.08f, 0.08f, 0.06f), 0.38f, 0.11f,
                255, 78, 170, 255, 188, 228, sSmall,
                "Effect/Heart.i3i"),
            new("Cupid_15_PawsR",       9.45f, 1.35f, 1.20f, 0.20f, 2, 4,
                new(0.22f, 1.46f, 0.55f), new(0.08f, 0.08f, 0.06f), 0.38f, 0.11f,
                255, 78, 170, 255, 188, 228, sSmall,
                "Effect/Heart.i3i"),
            new("Cupid_16_PawsBounce",  9.80f, 1.25f, 1.10f, 0.22f, 2, 4,
                new(0.09f, 1.55f, 0.55f), new(0.24f, 0.12f, 0.10f), 0.40f, 0.11f,
                255, 145, 215, 255, 230, 248, sSmall,
                "Effect/X-MAS2023_small_Star_N_Heart.i3i"),
            new("Cupid_17_HandTrail",  10.40f, 1.10f, 0.95f, 0.20f, 1, 4,
                new(-0.02f, 1.32f, 0.42f), new(0.18f, 0.10f, 0.08f), 0.32f, 0.10f,
                255, 215, 245, 255, 175, 225, sSpk,
                "Effect/blurred sharp star.i3i"),

            // === 4. DETIK 11.0-13.5s: SLEEP CHEEK (samping pipi) & BLOW KISS (maju ke kamera) ===
            new("Cupid_18_CheekSoft",  11.40f, 1.55f, 1.40f, 0.32f, 1, 3,
                new(-0.02f, 1.55f, 0.16f), new(0.10f, 0.12f, 0.08f), 0.28f, 0.12f,
                255, 140, 210, 255, 215, 238, sMed,
                "Effect/Heart_White_2Seqs.i3i", 64f, 64f, 2, true),
            new("Cupid_19_CheekSpark", 11.80f, 1.30f, 1.10f, 0.28f, 1, 3,
                new(0.04f, 1.62f, 0.18f), new(0.12f, 0.10f, 0.06f), 0.26f, 0.10f,
                255, 230, 250, 255, 195, 235, sSpk,
                "Effect/blurred sharp star.i3i"),
            new("Cupid_20_KissStart",  13.42f, 1.40f, 1.25f, 0.00f, 2, 2,
                new(0.06f, 1.54f, 0.62f), new(0.06f, 0.06f, 0.06f), 0.42f, 0.15f,
                255, 50, 130, 255, 155, 210, sHero,
                "Effect/Exp_V_Heart01.i3i", 64f, 64f, 1, false),
            new("Cupid_21_KissMidCam", 13.68f, 1.35f, 1.20f, 0.20f, 2, 5,
                new(0.08f, 1.56f, 0.96f), new(0.18f, 0.14f, 0.12f), 0.50f, 0.13f,
                255, 70, 155, 255, 175, 222, sMed,
                "Effect/Fir_PinkyPig_Heart.i3i"),
            new("Cupid_22_KissSpread", 13.95f, 1.30f, 1.15f, 0.20f, 2, 5,
                new(0.08f, 1.60f, 1.32f), new(0.34f, 0.24f, 0.14f), 0.52f, 0.11f,
                255, 105, 195, 255, 210, 238, sSmall,
                "Effect/Heart_White_2Seqs.i3i", 64f, 64f, 2, true),

            // === 5. DETIK 13.5-15.5s: SHORT WAVE (ringan di tangan kanan, tidak menutupi wajah) ===
            new("Cupid_23_WaveTrail1", 15.10f, 0.95f, 0.85f, 0.00f, 2, 2,
                new(0.14f, 1.66f, 0.26f), new(0.10f, 0.08f, 0.06f), 0.32f, 0.11f,
                255, 120, 200, 255, 215, 240, sSmall,
                "Effect/Heart_White_2Seqs.i3i", 64f, 64f, 2, true),
            new("Cupid_24_WaveTrail2", 15.42f, 0.95f, 0.85f, 0.00f, 2, 2,
                new(0.04f, 1.72f, 0.28f), new(0.12f, 0.10f, 0.06f), 0.34f, 0.11f,
                255, 145, 215, 255, 230, 245, sSmall,
                "Effect/X-MAS2023_small_Star_N_Heart.i3i"),

            // === 6. DETIK 15.5-17.5s: CUPID BOW-DRAW CHARGE + PINK ARROW + TRAIL + TIP BURST ===
            new("Cupid_25_BowCharge",  16.45f, 0.55f, 0.50f, 0.00f, 2, 2,
                new(0.35f, 1.48f, 0.28f), new(0.06f, 0.06f, 0.06f), 0.28f, 0.13f,
                255, 225, 150, 255, 125, 195, sSpk,
                "Effect/Tex_Flare_01.i3i"),
            new("Cupid_26_ArrowSprA",  16.95f, 0.55f, 0.45f, 0.00f, 2, 2,
                new(0.86f, 1.50f, 0.43f), new(0.04f, 0.04f, 0.04f), 0.72f, 0.18f,
                255, 90, 185, 255, 230, 160, sArw,
                "Effect/Arrow_01.i3i", EmitDirPbYUp: Vector3.Normalize(new Vector3(0.841f, 0.272f, 0.468f))),
            new("Cupid_27_ArrowSprB",  17.08f, 0.60f, 0.50f, 0.00f, 2, 2,
                new(1.18f, 1.60f, 0.61f), new(0.05f, 0.05f, 0.05f), 0.85f, 0.18f,
                255, 75, 170, 255, 235, 175, sArw,
                "Effect/Arrow_01.i3i", EmitDirPbYUp: Vector3.Normalize(new Vector3(0.841f, 0.272f, 0.468f))),
            new("Cupid_28_ArrowTrail", 17.00f, 0.75f, 0.65f, 0.12f, 2, 5,
                new(1.06f, 1.56f, 0.55f), new(0.26f, 0.12f, 0.18f), 0.60f, 0.11f,
                255, 110, 195, 255, 225, 240, sSmall,
                "Effect/Heart.i3i"),
            new("Cupid_29_ArrowBurst", 17.18f, 0.85f, 0.75f, 0.00f, 4, 4,
                new(1.46f, 1.69f, 0.77f), new(0.22f, 0.18f, 0.18f), 0.58f, 0.13f,
                255, 55, 145, 255, 180, 225, sPop,
                "Effect/Exp_V_Heart01.i3i", 64f, 64f, 1, false),

            // === 7. DETIK 17.5-19.0s: POINT CAMERA BIG HEART -> SHATTER + FINALE RING (< 18.90s!) ===
            new("Cupid_30_PointHero",  17.90f, 0.52f, 0.48f, 0.00f, 1, 1,
                new(0.29f, 1.45f, 0.80f), new(0.02f, 0.02f, 0.02f), 0.30f, 0.16f,
                255, 45, 130, 255, 155, 210, sArw,
                "Effect/Exp_V_Heart01.i3i", 64f, 64f, 1, false),
            new("Cupid_31_Shatter",    18.22f, 0.65f, 0.62f, 0.00f, 6, 6,
                new(0.29f, 1.48f, 0.86f), new(0.36f, 0.26f, 0.18f), 0.54f, 0.11f,
                255, 105, 195, 255, 215, 240, sSmall,
                "Effect/Heart_White_2Seqs.i3i", 64f, 64f, 2, true),
            new("Cupid_32_FinaleRing", 18.10f, 0.78f, 0.75f, 0.00f, 4, 4,
                new(0.02f, 1.15f, 0.04f), new(0.58f, 0.12f, 0.58f), 0.26f, 0.15f,
                255, 75, 165, 255, 185, 228, sRing,
                "Effect/Fir_PinkyPig_HeartsAround.i3i"),
            new("Cupid_33_FinaleHalo", 18.15f, 0.72f, 0.70f, 0.00f, 6, 6,
                new(0.00f, 1.24f, 0.04f), new(0.62f, 0.14f, 0.62f), 0.30f, 0.11f,
                255, 120, 205, 255, 225, 245, sSmall,
                "Effect/Heart.i3i")
        };

        var f = new I3R2File
        {
            VerMajor = tpl.VerMajor,
            VerMinor = tpl.VerMinor,
            HeaderTail = (byte[])tpl.HeaderTail.Clone(),
            StringTrailingCrLf = tpl.StringTrailingCrLf
        };

        ulong AddObj(string typeName, byte[] payload, string? extPath = null)
        {
            f.InternString(typeName);
            ushort lid = f.NextLowId();
            ulong oid = extPath != null ? f.MakeExternalId(extPath, lid) : lid;
            f.Objects.Add(new I3R2Object
            {
                TypeName = typeName,
                ObjId = oid,
                ReportedSize = (ulong)payload.Length,
                Payload = payload,
                ExtPath = extPath
            });
            return oid;
        }

        var texCache = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
        var tsiIds = new List<uint>(specs.Count);

        foreach (var sp in specs)
        {
            if (sp.StartTime < 0f || sp.StartTime + sp.Duration > 18.99f)
                throw new InvalidDataException($"Emitter '{sp.Name}' exceeds 19.0s loop boundary!");
            if (sp.EmitInterval == 0f && sp.StartTime + sp.Life > 18.99f)
                throw new InvalidDataException($"Burst emitter '{sp.Name}' life ({sp.StartTime + sp.Life:F2}s) exceeds 19.0s loop boundary!");

            ulong ktScale = AddObj("i3KeyframeTable", PackKeyframeTable(sp.ScaleCurve, null));
            ulong ktVel   = AddObj("i3KeyframeTable", PackKeyframeTable(Enumerable.Repeat(sp.VelMag, 10).ToArray(), null));
            ulong ktR     = AddObj("i3KeyframeTable", PackKeyframeTable(new float[] { sp.R0, sp.R1 }, new[] { 0f, 1f }));
            ulong ktG     = AddObj("i3KeyframeTable", PackKeyframeTable(new float[] { sp.G0, sp.G1 }, new[] { 0f, 1f }));
            ulong ktB     = AddObj("i3KeyframeTable", PackKeyframeTable(new float[] { sp.B0, sp.B1 }, new[] { 0f, 1f }));
            ulong ktA     = AddObj("i3KeyframeTable", PackKeyframeTable(new[] { 0f, 255f, 240f, 0f }, new[] { 0f, 0.14f, 0.72f, 1f }));
            ulong ktRot   = AddObj("i3KeyframeTable", PackKeyframeTable(
                new[] { 0.50f, 0.65f, 0.94f, 0.60f, 0.40f, 0.75f, 1.10f, 0.65f, 0.45f, 0.50f }, null));

            byte[] piv = (byte[])pivTplObj.Payload.Clone();
            // PIV2 authentic layout:
            //   +0x008 = Emitter Duration (sp.Duration)
            //   +0x00C = Individual Particle Life (sp.Life)
            //   +0x018 = EmitCount, +0x01C = MaxCount (sufficient pool), +0x020 = InitialCount
            uint poolMax;
            uint initCnt;
            if (sp.EmitInterval <= 0.001f)
            {
                poolMax = Math.Max(sp.MaxCount, sp.EmitCount);
                initCnt = poolMax;
            }
            else
            {
                int liveWaves = (int)MathF.Ceiling(sp.Life / sp.EmitInterval) + 1;
                uint neededPool = (uint)Math.Clamp(liveWaves * (int)sp.EmitCount, (int)sp.MaxCount, 24);
                poolMax = Math.Max(sp.MaxCount, neededPool);
                initCnt = sp.EmitCount;
            }

            BitConverter.GetBytes(sp.Duration).CopyTo(piv, 0x008);
            BitConverter.GetBytes(sp.Life).CopyTo(piv, 0x00C);
            BitConverter.GetBytes(sp.EmitInterval).CopyTo(piv, 0x010);
            BitConverter.GetBytes(sp.EmitInterval * 0.08f).CopyTo(piv, 0x014);
            BitConverter.GetBytes(sp.EmitCount).CopyTo(piv, 0x018);
            BitConverter.GetBytes(poolMax).CopyTo(piv, 0x01C);
            BitConverter.GetBytes(initCnt).CopyTo(piv, 0x020);
            BitConverter.GetBytes(sp.EmitPosPbYUp.X).CopyTo(piv, 0x034);
            BitConverter.GetBytes(sp.EmitPosPbYUp.Y).CopyTo(piv, 0x038);
            BitConverter.GetBytes(sp.EmitPosPbYUp.Z).CopyTo(piv, 0x03C);
            if (sp.EmitDirPbYUp.HasValue)
            {
                var d = sp.EmitDirPbYUp.Value;
                BitConverter.GetBytes(d.X).CopyTo(piv, 0x040);
                BitConverter.GetBytes(d.Y).CopyTo(piv, 0x044);
                BitConverter.GetBytes(d.Z).CopyTo(piv, 0x048);
            }
            BitConverter.GetBytes(sp.EmitVol.X).CopyTo(piv, 0x060);
            BitConverter.GetBytes(sp.EmitVol.Y).CopyTo(piv, 0x064);
            BitConverter.GetBytes(sp.EmitVol.Z).CopyTo(piv, 0x068);
            BitConverter.GetBytes(sp.EmitVol.X).CopyTo(piv, 0x06C);
            BitConverter.GetBytes((uint)ktScale).CopyTo(piv, 0x0A4);
            BitConverter.GetBytes(sp.BaseSize).CopyTo(piv, 0x0D0);
            BitConverter.GetBytes((uint)ktVel).CopyTo(piv, 0x0F0);
            BitConverter.GetBytes((uint)ktRot).CopyTo(piv, 0x118);
            BitConverter.GetBytes((uint)ktR).CopyTo(piv, 0x134);
            BitConverter.GetBytes((uint)ktG).CopyTo(piv, 0x138);
            BitConverter.GetBytes((uint)ktB).CopyTo(piv, 0x13C);
            BitConverter.GetBytes((uint)ktA).CopyTo(piv, 0x140);

            ulong idPiv = AddObj("i3ParticleInfo", piv);
            if (!texCache.TryGetValue(sp.TexturePath, out ulong idTex))
            {
                idTex = AddObj("i3Texture", Array.Empty<byte>(), extPath: sp.TexturePath);
                texCache[sp.TexturePath] = idTex;
            }
            ulong idTsq = sp.TsqCount > 0
                ? AddObj("i3TextureSequence", PackTsq1((uint)idTex, sp.TsqWidth, sp.TsqHeight, sp.TsqCount, 0.10f, sp.TsqRandom))
                : 0UL;
            ulong idPtc = AddObj("i3Particle", PackParticle(sp.Name, (uint)idPiv, (uint)idTex, (uint)idTsq, ptc3Tail));
            ulong idTsi = AddObj("i3TimeSequenceInfo", PackTimeSeqInfo(sp.StartTime, sp.Duration, (uint)idPtc));
            tsiIds.Add((uint)idTsi);
        }

        ulong idTseq = AddObj("i3TimeSequence", PackTimeSeq(tsiIds.ToArray()));
        ulong idSgi  = AddObj("i3SceneGraphInfo", PackSgi1((uint)idTseq));
        f.RootId = (uint)idSgi;

        byte[] outBytes = I3ChrCodec.WriteBytes(f);
        byte[] rtBytes = I3ChrCodec.WriteBytes(I3ChrCodec.ReadBytes(outBytes));
        if (!outBytes.AsSpan().SequenceEqual(rtBytes))
            throw new InvalidDataException("Full Cupid FX .i3s failed byte-exact round-trip verification!");

        var parsed = ParseEffectI3s(outBytes, "Effect/H/Emote_Cupid_Dance_FX.i3s");
        if (!parsed.HasValidSgi1Header || parsed.Emitters.Count != specs.Count)
            throw new InvalidDataException($"Full Cupid FX SGI1 check failed: valid={parsed.HasValidSgi1Header}, emitters={parsed.Emitters.Count}/{specs.Count}");

        return outBytes;
    }

    public static (RoundTripResult RoundTrip, I3EffectScene Scene) VerifyEffectBytes(string label, byte[] i3sBytes)
    {
        byte[] rebuilt = I3ChrCodec.WriteBytes(I3ChrCodec.ReadBytes(i3sBytes));
        var rt = Apf3Codec.CompareBytes(label, i3sBytes, rebuilt);
        var sc = ParseEffectI3s(i3sBytes, label);
        return (rt, sc);
    }

    private static byte[] PackKeyframeTable(float[] values, float[]? times)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write((uint)values.Length);
        bw.Write(times != null ? 1u : 0u);
        bw.Write(0u);
        foreach (float v in values) bw.Write(v);
        if (times != null)
            foreach (float t in times) bw.Write(t);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] PackTsq1(uint texExtId, float w, float h, uint count, float interval, bool randomFrame = false)
    {
        byte[] buf = new byte[64 + (int)count * 4];
        Encoding.ASCII.GetBytes("TSQ1").CopyTo(buf, 0);
        BitConverter.GetBytes(randomFrame ? 0x0Eu : 0x02u).CopyTo(buf, 4);
        BitConverter.GetBytes(w).CopyTo(buf, 8);
        BitConverter.GetBytes(h).CopyTo(buf, 12);
        BitConverter.GetBytes(interval).CopyTo(buf, 16);
        BitConverter.GetBytes(count).CopyTo(buf, 20);
        BitConverter.GetBytes(count == 1 ? 1u : 0u).CopyTo(buf, 24);
        BitConverter.GetBytes(texExtId).CopyTo(buf, 28);
        return buf;
    }

    private static byte[] PackParticle(string name, uint pivId, uint texExtId, uint tsqId, byte[] ptc3Tail)
    {
        byte[] nb = Encoding.ASCII.GetBytes(name);
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write((byte)nb.Length);
        bw.Write(nb);
        bw.Write(Encoding.ASCII.GetBytes("INF2"));
        bw.Write(0x00002201u);
        bw.Write(0u);
        bw.Write(0u);
        bw.Write(Encoding.ASCII.GetBytes("PTC3"));
        bw.Write(pivId);
        bw.Write(texExtId);
        bw.Write(tsqId);
        bw.Write(0u);
        bw.Write(ptc3Tail);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] PackTimeSeqInfo(float startTime, float duration, uint targetRef)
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

    private static byte[] PackTimeSeq(uint[] tsiIds)
    {
        byte[] nb = Encoding.ASCII.GetBytes("i3TimeSequence");
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write((byte)nb.Length);
        bw.Write(nb);
        bw.Write(Encoding.ASCII.GetBytes("INF2"));
        bw.Write(0u);
        bw.Write(0u);
        bw.Write(0u);
        bw.Write((uint)tsiIds.Length);
        foreach (uint id in tsiIds) bw.Write(id);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] PackSgi1(uint instanceSgId)
    {
        // Exact 41-byte SGI1 root header matching vanilla Emote_Air_Kiss_Heart.i3s:
        // [0x00] "SGI1" [12 zero bytes] [uint32 instanceSgId] [20 zero bytes]
        byte[] buf = new byte[41];
        buf[0] = 0x00;
        Encoding.ASCII.GetBytes("SGI1").CopyTo(buf, 1);
        BitConverter.GetBytes(instanceSgId).CopyTo(buf, 17);
        return buf;
    }
}
