using System.IO;
using System.Numerics;
using System.Text;

namespace PBEmoteStudio.Core;

public sealed class BoneInfo
{
    public int Index { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Parent { get; set; }
    public int Depth { get; set; }
    public Matrix4x4 LocalMatrix { get; set; }
    public Matrix4x4 WorldMatrix { get; set; }
    public Matrix4x4 InvBindMatrix { get; set; }
    public bool UsedByEmote { get; set; }
}

public sealed class SkinnedSubMesh
{
    public string Name { get; set; } = string.Empty;
    public Vector3[] BindPositions { get; set; } = Array.Empty<Vector3>();
    public Vector3[] BindNormals { get; set; } = Array.Empty<Vector3>();
    public byte[] BoneIdx0 { get; set; } = Array.Empty<byte>();
    public byte[] BoneIdx1 { get; set; } = Array.Empty<byte>();
    public byte[] BoneIdx2 { get; set; } = Array.Empty<byte>();
    public float[] Weight0 { get; set; } = Array.Empty<float>();
    public float[] Weight1 { get; set; } = Array.Empty<float>();
    public float[] Weight2 { get; set; } = Array.Empty<float>();
    public int[] TriangleIndices { get; set; } = Array.Empty<int>();
}

public sealed class CharacterRigData
{
    public string Name { get; set; } = string.Empty;
    public List<BoneInfo> Bones { get; set; } = new();
    public List<SkinnedSubMesh> SubMeshes { get; set; } = new();
    public Dictionary<string, int> BoneIndexByName { get; set; } = new(StringComparer.Ordinal);
}

public static class I3SkeletonAndMeshLoader
{
    public static readonly HashSet<string> EmoteBoneNames = new(StringComparer.Ordinal)
    {
        "Root", "Pivot", "IK", "Pelvis", "Spine1", "Spine2", "Spine3", "Neck", "Head",
        "L Clavicle", "L UpperArm", "L Forearm", "L Hand",
        "L Thumb1", "L Thumb2", "L Thumb3", "L Index1", "L Index2", "L Index3", "L Middle1", "L Middle2", "L Middle3",
        "R Clavicle", "R UpperArm", "R Forearm", "R Hand",
        "R Thumb1", "R Thumb2", "R Thumb3", "R Index1", "R Index2", "R Index3", "R Middle1", "R Middle2", "R Middle3",
        "L Thigh", "L Calf", "L Foot", "L Toe",
        "R Thigh", "R Calf", "R Foot", "R Toe"
    };

    public static CharacterRigData LoadFromCharaPack(string packPath, string rigName)
    {
        byte[] packData = File.ReadAllBytes(packPath);
        int i3sStart = FindSubI3R2(packData, 4);
        if (i3sStart < 0)
            throw new InvalidDataException($"No embedded I3S (I3R2) found inside {packPath}");

        uint ocnt = BitConverter.ToUInt32(packData, i3sStart + 0x20);
        ulong ooff = BitConverter.ToUInt64(packData, i3sStart + 0x24);
        ulong osz = BitConverter.ToUInt64(packData, i3sStart + 0x2C);
        ulong maxEnd = ooff + osz;
        for (int i = 0; i < ocnt; i++)
        {
            int eo = i3sStart + (int)ooff + i * 28;
            ulong off = BitConverter.ToUInt64(packData, eo + 12);
            ulong sz = BitConverter.ToUInt64(packData, eo + 20);
            if (off + sz > maxEnd) maxEnd = off + sz;
        }

        byte[] i3s = packData[i3sStart..(i3sStart + (int)maxEnd)];
        return ParseI3S(i3s, rigName);
    }

    public static CharacterRigData ParseI3S(byte[] i3s, string rigName)
    {
        ulong strOff = BitConverter.ToUInt64(i3s, 0x10);
        ulong strSz = BitConverter.ToUInt64(i3s, 0x18);
        uint ocnt = BitConverter.ToUInt32(i3s, 0x20);
        ulong ooff = BitConverter.ToUInt64(i3s, 0x24);
        string[] strs = Encoding.ASCII.GetString(i3s, (int)strOff, (int)strSz).Split("\r\n");

        var objs = new Dictionary<ulong, (int idx, string cn, int off, int sz)>();
        var order = new List<ulong>((int)ocnt);

        for (int i = 0; i < ocnt; i++)
        {
            int eo = (int)ooff + i * 28;
            uint tidx = BitConverter.ToUInt32(i3s, eo);
            ulong oid = BitConverter.ToUInt64(i3s, eo + 4);
            int off = (int)BitConverter.ToUInt64(i3s, eo + 12);
            int sz = (int)BitConverter.ToUInt64(i3s, eo + 20);
            string cn = tidx < strs.Length ? strs[tidx] : $"#{tidx}";
            objs[oid] = (i, cn, off, sz);
            order.Add(oid);
        }

        // Find the 63-bone i3BoneMatrixListAttr (3rd-person character skeleton used by Emotes)
        ulong bmaId = 0;
        foreach (ulong oid in order)
        {
            var (_, cn, off, sz) = objs[oid];
            if (cn == "i3BoneMatrixListAttr" && sz >= 48 && Encoding.ASCII.GetString(i3s, off, 4) == "BMA2")
            {
                uint cnt = BitConverter.ToUInt32(i3s, off + 4);
                if (cnt == 63) { bmaId = oid; break; }
                if (bmaId == 0) bmaId = oid;
            }
        }
        if (bmaId == 0) throw new InvalidDataException("No BMA2 skeleton found in I3S.");

        // Find the i3Skeleton referencing bmaId, then the 3rd-person i3LOD referencing that skeleton
        ulong skelId = 0;
        foreach (ulong oid in order)
        {
            var (_, cn, off, _) = objs[oid];
            if (cn == "i3Skeleton" && Encoding.ASCII.GetString(i3s, off, 4) == "SKT1")
            {
                uint refBma = BitConverter.ToUInt32(i3s, off + 8);
                if (refBma == bmaId) { skelId = oid; break; }
            }
        }

        // Parse 63 bones + InvBind matrices
        var (_, _, bmaOff, _) = objs[bmaId];
        uint boneCount = BitConverter.ToUInt32(i3s, bmaOff + 4);
        uint invMatId = BitConverter.ToUInt32(i3s, bmaOff + 8);
        var (_, _, invOff, _) = objs[invMatId];

        var rig = new CharacterRigData { Name = rigName };
        var worldMats = new Matrix4x4[boneCount];
        for (int k = 0; k < boneCount; k++)
        {
            int eo = bmaOff + 0x30 + k * 128;
            int z = Array.IndexOf(i3s, (byte)0, eo, 32);
            string bname = Encoding.ASCII.GetString(i3s, eo, z >= 0 ? z - eo : 32);
            int parent = BitConverter.ToInt32(i3s, eo + 32);
            Matrix4x4 local = ReadRowMajorMatrix(i3s, eo + 48);
            int depth = BitConverter.ToInt32(i3s, eo + 112);
            Matrix4x4 invBind = ReadRowMajorMatrix(i3s, invOff + 4 + k * 64);
            Matrix4x4 world = parent < 0 ? local : local * worldMats[parent];
            worldMats[k] = world;

            rig.Bones.Add(new BoneInfo
            {
                Index = k,
                Name = bname,
                Parent = parent,
                Depth = depth,
                LocalMatrix = local,
                WorldMatrix = world,
                InvBindMatrix = invBind,
                UsedByEmote = EmoteBoneNames.Contains(bname)
            });
            rig.BoneIndexByName[bname] = k;
        }

        // Collect all i3GeometryAttr belonging to the highest-detail 3rd-person i3LOD for skelId
        // (Note: on Female, LOD0 id=0x52 is 1st-person arms/body partial, LOD1 id=0x89 is full 3rd-person body;
        //  on Male, LOD1 id=0xA2 is full 3rd-person body. Pick the LOD referencing skelId with the most total triangles!)
        var lodRanges = new List<(ulong lodId, ulong lodSkel, int startOrderIdx, int endOrderIdx)>();
        int prevLodOrder = -1;
        for (int i = 0; i < order.Count; i++)
        {
            var (_, cn, off, _) = objs[order[i]];
            if (cn == "i3LOD")
            {
                uint lSkel = BitConverter.ToUInt32(i3s, off + 8);
                lodRanges.Add((order[i], lSkel, prevLodOrder + 1, i));
                prevLodOrder = i;
            }
        }

        // Choose the 63-bone LOD that has the most triangles (this automatically picks the full 3rd-person body!)
        (ulong lodId, ulong lodSkel, int startOrderIdx, int endOrderIdx)? bestLod = null;
        int bestTris = -1;
        foreach (var lr in lodRanges)
        {
            if (lr.lodSkel != skelId) continue;
            int totalTris = 0;
            for (int i = lr.startOrderIdx; i < lr.endOrderIdx; i++)
            {
                var (_, cn, off, _) = objs[order[i]];
                if (cn == "i3GeometryAttr")
                    totalTris += (int)BitConverter.ToUInt32(i3s, off + 5);
            }
            if (totalTris > bestTris)
            {
                bestTris = totalTris;
                bestLod = lr;
            }
        }

        if (bestLod != null)
        {
            int meshIdx = 0;
            for (int i = bestLod.Value.startOrderIdx; i < bestLod.Value.endOrderIdx; i++)
            {
                var (_, cn, off, _) = objs[order[i]];
                if (cn != "i3GeometryAttr") continue;
                byte primType = i3s[off + 4];
                if (primType != 4) continue; // 4 = TriangleList
                uint primCnt = BitConverter.ToUInt32(i3s, off + 5);
                uint startIdx = BitConverter.ToUInt32(i3s, off + 9);
                uint vaId = BitConverter.ToUInt32(i3s, off + 13);
                uint iaId = BitConverter.ToUInt32(i3s, off + 17);
                if (!objs.TryGetValue(vaId, out var vaEntry)) continue;

                var sub = ParseGeometry(i3s, vaEntry.off, vaEntry.sz, iaId != 0 && objs.TryGetValue(iaId, out var iaEntry) ? iaEntry : null, (int)primCnt, (int)startIdx, (int)boneCount, $"Part_{meshIdx++}");
                if (sub != null) rig.SubMeshes.Add(sub);
            }
        }

        return rig;
    }

    private static SkinnedSubMesh? ParseGeometry(
        byte[] i3s,
        int vaOff,
        int vaSz,
        (int idx, string cn, int off, int sz)? iaEntry,
        int primCnt,
        int startIdx,
        int maxBones,
        string name)
    {
        if (Encoding.ASCII.GetString(i3s, vaOff, 4) != "VA30") return null;
        uint fmt = BitConverter.ToUInt32(i3s, vaOff + 4);
        int vcnt = (int)BitConverter.ToUInt32(i3s, vaOff + 8);
        if (vcnt <= 0) return null;

        int stride = (vaSz - 40) / vcnt;
        int texCnt = (int)((fmt >> 10) & 0xF);
        bool hasBidx = (fmt & 0x80) != 0;
        int bwCnt = (int)((fmt >> 18) & 0x3);
        int bidxOff = 24 + texCnt * 8;
        int bwOff = bidxOff + 4;
        if (bidxOff > stride) return null;

        var pos = new Vector3[vcnt];
        var nrm = new Vector3[vcnt];
        var bi0 = new byte[vcnt];
        var bi1 = new byte[vcnt];
        var bi2 = new byte[vcnt];
        var w0 = new float[vcnt];
        var w1 = new float[vcnt];
        var w2 = new float[vcnt];

        for (int v = 0; v < vcnt; v++)
        {
            int vo = vaOff + 40 + v * stride;
            pos[v] = new Vector3(
                BitConverter.ToSingle(i3s, vo),
                BitConverter.ToSingle(i3s, vo + 4),
                BitConverter.ToSingle(i3s, vo + 8));
            nrm[v] = new Vector3(
                BitConverter.ToSingle(i3s, vo + 12),
                BitConverter.ToSingle(i3s, vo + 16),
                BitConverter.ToSingle(i3s, vo + 20));

            if (hasBidx && bidxOff + 4 <= stride)
            {
                byte b0 = i3s[vo + bidxOff];
                byte b1 = i3s[vo + bidxOff + 1];
                byte b2 = i3s[vo + bidxOff + 2];
                bi0[v] = b0 < maxBones ? b0 : (byte)0;
                bi1[v] = b1 < maxBones ? b1 : (byte)0;
                bi2[v] = b2 < maxBones ? b2 : (byte)0;

                if (bwCnt == 0)
                {
                    w0[v] = 1f; w1[v] = 0f; w2[v] = 0f;
                }
                else if (bwCnt == 1 && bwOff + 4 <= stride)
                {
                    float a = Math.Clamp(BitConverter.ToSingle(i3s, vo + bwOff), 0f, 1f);
                    w0[v] = a; w1[v] = Math.Max(0f, 1f - a); w2[v] = 0f;
                }
                else if (bwCnt >= 2 && bwOff + 8 <= stride)
                {
                    float a = Math.Clamp(BitConverter.ToSingle(i3s, vo + bwOff), 0f, 1f);
                    float b = Math.Clamp(BitConverter.ToSingle(i3s, vo + bwOff + 4), 0f, 1f);
                    w0[v] = a; w1[v] = b; w2[v] = Math.Max(0f, 1f - a - b);
                }
                else
                {
                    w0[v] = 1f;
                }
            }
            else
            {
                w0[v] = 1f;
            }
        }

        int idxCount = primCnt * 3;
        var indices = new int[idxCount];
        if (iaEntry != null && Encoding.ASCII.GetString(i3s, iaEntry.Value.off, 4) == "IIA2")
        {
            int iaBase = iaEntry.Value.off + 32;
            int iaTotal = (int)BitConverter.ToUInt32(i3s, iaEntry.Value.off + 4);
            for (int i = 0; i < idxCount; i++)
            {
                int src = startIdx + i;
                int vi = src < iaTotal ? BitConverter.ToUInt16(i3s, iaBase + src * 2) : 0;
                indices[i] = vi < vcnt ? vi : 0;
            }
        }
        else
        {
            for (int i = 0; i < idxCount; i++)
            {
                int vi = startIdx + i;
                indices[i] = vi < vcnt ? vi : 0;
            }
        }

        return new SkinnedSubMesh
        {
            Name = name,
            BindPositions = pos,
            BindNormals = nrm,
            BoneIdx0 = bi0,
            BoneIdx1 = bi1,
            BoneIdx2 = bi2,
            Weight0 = w0,
            Weight1 = w1,
            Weight2 = w2,
            TriangleIndices = indices
        };
    }

    public static Matrix4x4[] EvaluateWorldPose(CharacterRigData rig, Apf3File? apf, Apf3Animation? anim, float timeSec)
    {
        var world = new Matrix4x4[rig.Bones.Count];
        var trackMap = anim?.BuildTrackMap();

        for (int i = 0; i < rig.Bones.Count; i++)
        {
            var b = rig.Bones[i];
            Matrix4x4 local = b.LocalMatrix;
            if (apf != null && trackMap != null && trackMap.TryGetValue(b.Name, out var tr))
            {
                var (tOpt, rOpt) = apf.SampleTrack(tr, timeSec);
                Vector3 t = tOpt ?? new Vector3(local.M41, local.M42, local.M43);
                if (rOpt.HasValue)
                {
                    // Verified convention: M_i3_row = Transpose(QuatToMatCol(q))
                    // System.Numerics Matrix4x4.CreateFromQuaternion builds row-vector rotation matrix:
                    // Wait: verify sign! Let's build explicit Transpose(QuatToMatCol(q)) so it matches 100% with our verified Python FK!
                    local = BuildRowMajorFromQuatAndTrans(rOpt.Value, t);
                }
                else
                {
                    local.M41 = t.X; local.M42 = t.Y; local.M43 = t.Z;
                }
            }

            world[i] = b.Parent < 0 ? local : local * world[b.Parent];
        }
        return world;
    }

    public static Matrix4x4 BuildRowMajorFromQuatAndTrans(Quaternion q, Vector3 t)
    {
        float len = q.Length();
        if (len > 1e-8f) q = Quaternion.Normalize(q);
        else q = Quaternion.Identity;

        float x = q.X, y = q.Y, z = q.Z, w = q.W;
        // Column-vector rotation matrix R_col:
        //   r00 = 1 - 2(yy+zz), r01 = 2(xy-zw),     r02 = 2(xz+yw)
        //   r10 = 2(xy+zw),     r11 = 1 - 2(xx+zz), r12 = 2(yz-xw)
        //   r20 = 2(xz-yw),     r21 = 2(yz+xw),     r22 = 1 - 2(xx+yy)
        // Row-major i3 matrix = Transpose(R_col), with translation on row 4 (M41..M43):
        return new Matrix4x4(
            1f - 2f * (y * y + z * z), 2f * (x * y + z * w),      2f * (x * z - y * w),      0f,
            2f * (x * y - z * w),      1f - 2f * (x * x + z * z), 2f * (y * z + x * w),      0f,
            2f * (x * z + y * w),      2f * (y * z - x * w),      1f - 2f * (x * x + y * y), 0f,
            t.X,                       t.Y,                       t.Z,                       1f);
    }

    private static Matrix4x4 ReadRowMajorMatrix(byte[] d, int off)
    {
        return new Matrix4x4(
            BitConverter.ToSingle(d, off + 0),  BitConverter.ToSingle(d, off + 4),  BitConverter.ToSingle(d, off + 8),  BitConverter.ToSingle(d, off + 12),
            BitConverter.ToSingle(d, off + 16), BitConverter.ToSingle(d, off + 20), BitConverter.ToSingle(d, off + 24), BitConverter.ToSingle(d, off + 28),
            BitConverter.ToSingle(d, off + 32), BitConverter.ToSingle(d, off + 36), BitConverter.ToSingle(d, off + 40), BitConverter.ToSingle(d, off + 44),
            BitConverter.ToSingle(d, off + 48), BitConverter.ToSingle(d, off + 52), BitConverter.ToSingle(d, off + 56), BitConverter.ToSingle(d, off + 60));
    }

    private static int FindSubI3R2(byte[] data, int start)
    {
        for (int i = start; i <= data.Length - 4; i++)
            if (data[i] == 'I' && data[i + 1] == '3' && data[i + 2] == 'R' && data[i + 3] == '2')
                return i;
        return -1;
    }
}
