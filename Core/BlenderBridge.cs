using System.IO;
using System.Net.Sockets;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace PBEmoteStudio.Core;

public static class BlenderBridge
{
    public static void ExportSkeletonJson(CharacterRigData rig, string outPath)
    {
        static float[] MatToArray(Matrix4x4 m) => new[]
        {
            m.M11, m.M12, m.M13, m.M14,
            m.M21, m.M22, m.M23, m.M24,
            m.M31, m.M32, m.M33, m.M34,
            m.M41, m.M42, m.M43, m.M44
        };

        var payload = new
        {
            name = rig.Name,
            coordinate_system = "Right-Handed Z-Up (+X Right, +Y Forward, +Z Up), row-major 4x4 (v' = v * M_local * M_parent)",
            total_bones = rig.Bones.Count,
            emote_bones_count = rig.Bones.Count(b => b.UsedByEmote),
            non_emote_bones = rig.Bones.Where(b => !b.UsedByEmote).Select(b => b.Name).ToList(),
            bones = rig.Bones.Select(b => new
            {
                index = b.Index,
                name = b.Name,
                parent = b.Parent,
                depth = b.Depth,
                local_matrix = MatToArray(b.LocalMatrix),
                world_matrix = MatToArray(b.WorldMatrix),
                inv_bind_matrix = MatToArray(b.InvBindMatrix),
                used_by_emote = b.UsedByEmote
            }).ToList()
        };

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        File.WriteAllText(outPath, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
    }

    public static async Task<(bool ok, string response)> SendSocketCommandAsync(string type, object parameters, int port = 9876)
    {
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync("127.0.0.1", port);
            using var stream = tcp.GetStream();
            stream.ReadTimeout = 30000;
            stream.WriteTimeout = 5000;

            string req = JsonSerializer.Serialize(new { type, @params = parameters });
            byte[] reqBytes = Encoding.UTF8.GetBytes(req);
            await stream.WriteAsync(reqBytes);

            var ms = new MemoryStream();
            var buf = new byte[65536];
            while (true)
            {
                int n = await stream.ReadAsync(buf);
                if (n <= 0) break;
                ms.Write(buf, 0, n);
                string txt = Encoding.UTF8.GetString(ms.ToArray());
                try
                {
                    using var doc = JsonDocument.Parse(txt);
                    return (true, txt);
                }
                catch (JsonException)
                {
                    // keep reading
                }
            }
            return (true, Encoding.UTF8.GetString(ms.ToArray()));
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public static async Task<(bool ok, string message)> SendEmoteToLiveBlenderAsync(
        string buildScriptPath,
        string skeletonJsonPath,
        string animJsonPath,
        string rigName,
        bool clearScene = false)
    {
        string clearSnippet = clearScene ? "bpy.ops.wm.read_homefile(use_empty=True)" : "";
        string pyCode = $@"
import sys, importlib.util, bpy
from mathutils import Matrix, Quaternion, Vector

spec = importlib.util.spec_from_file_location('pb_rig_mod', r'{buildScriptPath}')
mod = importlib.util.module_from_spec(spec)
spec.loader.exec_module(mod)

{clearSnippet}

sk, bones = mod.load_skeleton(r'{skeletonJsonPath}', use_43_only=True)
rig_name = '{rigName}'
if rig_name in bpy.data.objects:
    bpy.data.objects.remove(bpy.data.objects[rig_name], do_unlink=True)
arm = mod._build_armature_bpy(bpy, Matrix, sk, bones, rig_name)
mod._import_json_to_action_bpy(bpy, Matrix, Quaternion, Vector, arm, r'{animJsonPath}', 30, None)
print('PBEmoteStudio: Imported into Blender:', rig_name)
";
        var (ok, resp) = await SendSocketCommandAsync("execute_code", new { code = pyCode });
        return (ok, resp);
    }

    public static async Task<(bool ok, string message)> PullEmoteFromLiveBlenderAsync(
        string buildScriptPath,
        string skeletonJsonPath,
        string outJsonPath,
        string rigName,
        string animName)
    {
        string pyCode = $@"
import importlib.util, bpy
from mathutils import Matrix

spec = importlib.util.spec_from_file_location('pb_rig_mod', r'{buildScriptPath}')
mod = importlib.util.module_from_spec(spec)
spec.loader.exec_module(mod)

arm = bpy.data.objects.get('{rigName}')
if arm is None:
    raise RuntimeError('Armature {rigName} not found in Blender scene')
sk, _ = mod.load_skeleton(r'{skeletonJsonPath}', use_43_only=False)
mod._export_action_to_json_bpy(bpy, Matrix, arm, r'{outJsonPath}', 30, None, None, '{animName}', None, False, sk)
print('PBEmoteStudio: Exported from Blender -> {outJsonPath}')
";
        var (ok, resp) = await SendSocketCommandAsync("execute_code", new { code = pyCode });
        return (ok, resp);
    }
}
