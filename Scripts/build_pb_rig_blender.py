#!/usr/bin/env python3
"""
build_pb_rig_blender.py — Point Blank 3.123 Emote Armature Builder + JSON Anim I/O for Blender 4.x

Features:
  1. Builds exact 43-bone Emote (or full 63-bone) Armature for SWAT_Male / SWAT_Female
     from SWAT_Male_skeleton.json / SWAT_Female_skeleton.json (BMA2 extracted).
  2. Imports APF3 keyframe JSON (exported by pb_apf3_codec.py export-json) into a Blender Action.
  3. Exports the active Blender Action (sampled at 30 FPS) back to APF3-compatible keyframe JSON.
  4. Saves a ready-to-animate .blend file.
  5. Can also run `--selftest-math` outside Blender (using NumPy) to verify the exact
     row-major BMA2 <-> column-major Blender matrix_basis round-trip math.

Coordinate system (verified against PointBlank_NoVMP.exe & Salute.i3a FK):
  - BMA2 & APF3 are Right-Handed Z-Up (+X Right, +Y Forward, +Z Up) — native Blender Z-Up!
  - BMA2 stores row-major 4x4 matrices (v' = v * M_local * M_parent).
  - Blender mathutils.Matrix uses column-major v' = M_parent @ M_local @ v, so:
        M_bl = M_i3.transposed()
  - APF3 quaternion (x, y, z, w) maps directly to Blender Quaternion((w, x, y, z))
    with NO axis flip and NO conjugation.
  - Pose delta mapping:
        M_bl_basis = M_bl_rest_local.inverted() @ M_bl_anim_local
        M_bl_anim_local = M_bl_rest_local @ pose_bone.matrix_basis

Usage (headless Blender 4.x):
  blender --background --python build_pb_rig_blender.py -- --rig male --bones 43 \
    --import-json Salute_male.json --save-blend SWAT_Male_Salute.blend

  blender --background SWAT_Male_Salute.blend --python build_pb_rig_blender.py -- \
    --export-json Salute_edited.json --anim-name Salute --armature PB_SWAT_Male_Rig

Usage (pure Python math self-test, no Blender required):
  python build_pb_rig_blender.py --selftest-math --skeleton-json SWAT_Male_skeleton.json --import-json Salute_male.json
"""

from __future__ import annotations

import argparse
import json
import math
import os
import sys
from typing import Dict, List, Optional, Tuple

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
DEFAULT_MALE_SKEL = os.path.join(SCRIPT_DIR, "SWAT_Male_skeleton.json")
DEFAULT_FEMALE_SKEL = os.path.join(SCRIPT_DIR, "SWAT_Female_skeleton.json")

DEFAULT_TRANSLATED_BONES = {"Root", "L Clavicle", "R Clavicle"}


def row16_to_col4(m16: List[float]) -> List[List[float]]:
    """Transpose flat row-major 16-float i3Engine matrix into 4x4 column-vector matrix."""
    return [[float(m16[c * 4 + r]) for c in range(4)] for r in range(4)]


def parse_args(argv: List[str]) -> argparse.Namespace:
    if "--" in argv:
        argv = argv[argv.index("--") + 1 :]
    else:
        argv = argv[1:]

    parser = argparse.ArgumentParser(description="Build PB 3.123 Emote Armature in Blender & I/O keyframe JSON")
    parser.add_argument("--rig", choices=["male", "female", "both"], default="male")
    parser.add_argument("--bones", type=int, choices=[43, 63], default=43, help="43 = Emote bones only, 63 = full BMA2")
    parser.add_argument("--skeleton-json", default=None, help="Explicit path to skeleton JSON (overrides --rig default)")
    parser.add_argument("--armature", default=None, help="Existing armature object name (for export mode)")
    parser.add_argument("--import-json", default=None, help="APF3 animation JSON to import as a Blender Action")
    parser.add_argument("--export-json", default=None, help="Output APF3-compatible keyframe JSON from active Action")
    parser.add_argument("--anim-name", default=None, help="Action / emote name override")
    parser.add_argument("--anim-path", default=None, help="Internal .i3a path override for exported JSON")
    parser.add_argument("--fps", type=int, default=30)
    parser.add_argument("--frame-start", type=int, default=None)
    parser.add_argument("--frame-end", type=int, default=None)
    parser.add_argument("--save-blend", default=None, help="Save resulting Blender scene to .blend")
    parser.add_argument("--clear-scene", action="store_true", help="Remove default Cube/Light/Camera before building rig")
    parser.add_argument("--keep-all-trans", action="store_true", help="Export Translation channel for all bones, not just active ones")
    parser.add_argument("--selftest-math", action="store_true", help="Run pure-Python/NumPy matrix round-trip test without Blender")
    return parser.parse_args(argv)


def load_skeleton(path: str, use_43_only: bool) -> Tuple[dict, List[dict]]:
    with open(path, "r", encoding="utf-8-sig") as f:
        sk = json.load(f)
    bones_all = sk["bones"]
    if not use_43_only:
        return sk, bones_all

    by_idx = {b["index"]: b for b in bones_all}
    emote_bones = [b for b in bones_all if b.get("used_by_emote", False)]
    emote_names = {b["name"] for b in emote_bones}
    for b in emote_bones:
        p = b["parent"]
        if p >= 0 and by_idx[p]["name"] not in emote_names:
            raise ValueError(
                f"Emote bone '{b['name']}' depends on non-emote parent '{by_idx[p]['name']}'!"
            )
    return sk, emote_bones


def _compute_bone_visual_length(bone: dict, all_bones: List[dict], min_len: float = 0.035) -> float:
    by_idx = {b["index"]: b for b in all_bones}
    pos = bone["world_matrix"][12:15]
    child_dists = []
    for cand in all_bones:
        if cand["parent"] == bone["index"]:
            cpos = cand["world_matrix"][12:15]
            d = math.sqrt(sum((cpos[k] - pos[k]) ** 2 for k in range(3)))
            if d > 0.005:
                child_dists.append(d)
    if child_dists:
        return max(min_len, min(min(child_dists), 0.35))
    if bone["parent"] >= 0:
        ppos = by_idx[bone["parent"]]["world_matrix"][12:15]
        d = math.sqrt(sum((pos[k] - ppos[k]) ** 2 for k in range(3)))
        return max(min_len, min(d * 0.6, 0.12))
    return 0.12


def _sample_track_at_time(td: dict, t_sec: float) -> Tuple[Optional[List[float]], Optional[List[float]]]:
    kcnt = int(td.get("key_count", 1))
    times = td.get("times")
    ft = float(td.get("fixed_time", 0.0))
    t_vals = td.get("translations")
    r_vals = td.get("rotations_xyzw")

    def lerp_vec(a: List[float], b: List[float], u: float) -> List[float]:
        return [a[i] + (b[i] - a[i]) * u for i in range(len(a))]

    def slerp_xyzw(q0: List[float], q1: List[float], u: float) -> List[float]:
        dot = sum(q0[i] * q1[i] for i in range(4))
        q1_adj = [-c for c in q1] if dot < 0.0 else list(q1)
        dot = abs(dot)
        if dot > 0.9995:
            out = lerp_vec(q0, q1_adj, u)
        else:
            theta = math.acos(max(-1.0, min(1.0, dot)))
            st = math.sin(theta)
            w0 = math.sin((1.0 - u) * theta) / st
            w1 = math.sin(u * theta) / st
            out = [q0[i] * w0 + q1_adj[i] * w1 for i in range(4)]
        n = math.sqrt(sum(c * c for c in out))
        return [c / n for c in out] if n > 1e-12 else [0.0, 0.0, 0.0, 1.0]

    if kcnt <= 1:
        k0, k1, u = 0, 0, 0.0
    elif times:
        if t_sec <= times[0]:
            k0, k1, u = 0, 0, 0.0
        elif t_sec >= times[-1]:
            k0 = k1 = len(times) - 1
            u = 0.0
        else:
            k0 = 0
            while k0 + 1 < len(times) and times[k0 + 1] <= t_sec:
                k0 += 1
            k1 = min(k0 + 1, len(times) - 1)
            dt = times[k1] - times[k0]
            u = (t_sec - times[k0]) / dt if dt > 1e-8 else 0.0
    else:
        step = ft if ft > 1e-8 else (1.0 / 30.0)
        fpos = max(0.0, min(float(kcnt - 1), t_sec / step))
        k0 = int(math.floor(fpos))
        k1 = min(k0 + 1, kcnt - 1)
        u = fpos - k0

    tv = None
    if t_vals:
        tv = t_vals[0] if (td.get("const_t") or len(t_vals) == 1) else lerp_vec(t_vals[k0], t_vals[k1], u)
    rv = None
    if r_vals:
        rv = r_vals[0] if (td.get("const_r") or len(r_vals) == 1) else slerp_xyzw(r_vals[k0], r_vals[k1], u)
    return tv, rv


def _run_selftest_math(args: argparse.Namespace) -> int:
    import numpy as np

    skel_path = args.skeleton_json or DEFAULT_MALE_SKEL
    sk, bones = load_skeleton(skel_path, use_43_only=(args.bones == 43))
    print(f"[selftest] Loaded {sk['name']} ({len(bones)} bones, 43_only={args.bones == 43})")

    def q_xyzw_to_mat4(q, t):
        x, y, z, w = q
        m = np.eye(4, dtype=np.float64)
        m[0, 0] = 1 - 2 * (y * y + z * z)
        m[0, 1] = 2 * (x * y - z * w)
        m[0, 2] = 2 * (x * z + y * w)
        m[1, 0] = 2 * (x * y + z * w)
        m[1, 1] = 1 - 2 * (x * x + z * z)
        m[1, 2] = 2 * (y * z - x * w)
        m[2, 0] = 2 * (x * z - y * w)
        m[2, 1] = 2 * (y * z + x * w)
        m[2, 2] = 1 - 2 * (x * x + y * y)
        m[0, 3], m[1, 3], m[2, 3] = t
        return m

    def mat3_to_q_xyzw(m):
        tr = m[0, 0] + m[1, 1] + m[2, 2]
        if tr > 0:
            s = math.sqrt(tr + 1.0) * 2
            w = 0.25 * s
            x = (m[2, 1] - m[1, 2]) / s
            y = (m[0, 2] - m[2, 0]) / s
            z = (m[1, 0] - m[0, 1]) / s
        elif m[0, 0] > m[1, 1] and m[0, 0] > m[2, 2]:
            s = math.sqrt(1.0 + m[0, 0] - m[1, 1] - m[2, 2]) * 2
            w = (m[2, 1] - m[1, 2]) / s
            x = 0.25 * s
            y = (m[0, 1] + m[1, 0]) / s
            z = (m[0, 2] + m[2, 0]) / s
        elif m[1, 1] > m[2, 2]:
            s = math.sqrt(1.0 + m[1, 1] - m[0, 0] - m[2, 2]) * 2
            w = (m[0, 2] - m[2, 0]) / s
            x = (m[0, 1] + m[1, 0]) / s
            y = 0.25 * s
            z = (m[1, 2] + m[2, 1]) / s
        else:
            s = math.sqrt(1.0 + m[2, 2] - m[0, 0] - m[1, 1]) * 2
            w = (m[1, 0] - m[0, 1]) / s
            x = (m[0, 2] + m[2, 0]) / s
            y = (m[1, 2] + m[2, 1]) / s
            z = 0.25 * s
        n = math.sqrt(x * x + y * y + z * z + w * w)
        return np.array([x / n, y / n, z / n, w / n], dtype=np.float64)

    # Check rest hierarchy exactness
    by_idx = {b["index"]: b for b in bones}
    rest_local = {b["name"]: np.array(row16_to_col4(b["local_matrix"]), dtype=np.float64) for b in bones}
    rest_world = {b["name"]: np.array(row16_to_col4(b["world_matrix"]), dtype=np.float64) for b in bones}
    max_hier_err = 0.0
    for b in bones:
        bn = b["name"]
        expected = rest_local[bn] if b["parent"] < 0 else (rest_world[by_idx[b["parent"]]["name"]] @ rest_local[bn])
        max_hier_err = max(max_hier_err, float(np.max(np.abs(expected - rest_world[bn]))))
    print(f"[selftest] Max hierarchy error (W_parent @ L_rest vs W_rest): {max_hier_err:.2e}")

    if args.import_json:
        with open(args.import_json, "r", encoding="utf-8") as f:
            anim = json.load(f)
        fps = float(args.fps)
        n_frames = int(round(anim["duration"] * fps)) + 1
        max_pos_err = 0.0
        max_rot_err = 0.0
        for fi in range(n_frames):
            t_sec = fi / fps
            for b in bones:
                bn = b["name"]
                td = anim["tracks"].get(bn)
                if not td:
                    continue
                tv, rv = _sample_track_at_time(td, t_sec)
                ml = rest_local[bn]
                t_in = np.array(tv, dtype=np.float64) if tv is not None else ml[:3, 3]
                q_in = np.array(rv, dtype=np.float64) if rv is not None else mat3_to_q_xyzw(ml[:3, :3])
                q_in /= np.linalg.norm(q_in)
                m_anim = q_xyzw_to_mat4(q_in, t_in)
                # Blender import -> pose_bone.matrix_basis -> Blender export
                m_basis = np.linalg.inv(ml) @ m_anim
                m_rt = ml @ m_basis
                t_out = m_rt[:3, 3]
                q_out = mat3_to_q_xyzw(m_rt[:3, :3])
                pos_err = float(np.max(np.abs(t_out - t_in)))
                rot_err = float(1.0 - abs(np.dot(q_out, q_in)))
                max_pos_err = max(max_pos_err, pos_err)
                max_rot_err = max(max_rot_err, rot_err)
        print(
            f"[selftest] '{anim['name']}' ({n_frames} frames @ {fps:.0f}fps): "
            f"max_pos_err={max_pos_err:.2e}m, max_quat_err(1-|dot|)={max_rot_err:.2e}"
        )
    return 0


def _build_armature_bpy(bpy, Matrix, sk: dict, bones: List[dict], rig_name: str):
    arm_data = bpy.data.armatures.new(rig_name + "_Data")
    arm_obj = bpy.data.objects.new(rig_name, arm_data)
    bpy.context.collection.objects.link(arm_obj)
    bpy.context.view_layer.objects.active = arm_obj
    arm_obj.select_set(True)

    arm_data.display_type = "STICK"
    arm_obj.show_in_front = True

    by_idx = {b["index"]: b for b in bones}
    rest_local_map = {b["name"]: row16_to_col4(b["local_matrix"]) for b in bones}

    bpy.ops.object.mode_set(mode="EDIT")
    edit_bones = arm_data.edit_bones
    created: Dict[str, object] = {}

    # Create in depth/index order so parents already exist
    for b in sorted(bones, key=lambda x: (x["depth"], x["index"])):
        eb = edit_bones.new(b["name"])
        m_world = Matrix(row16_to_col4(b["world_matrix"]))
        blen = _compute_bone_visual_length(b, bones)
        eb.head = (0.0, 0.0, 0.0)
        eb.tail = (0.0, blen, 0.0)
        eb.matrix = m_world
        eb.length = blen
        eb.use_connect = False
        created[b["name"]] = eb

    for b in bones:
        if b["parent"] >= 0:
            pname = by_idx[b["parent"]]["name"]
            created[b["name"]].parent = created[pname]
            created[b["name"]].use_connect = False

    bpy.ops.object.mode_set(mode="POSE")
    for pb in arm_obj.pose.bones:
        pb.rotation_mode = "QUATERNION"

    bpy.ops.object.mode_set(mode="OBJECT")
    arm_obj["pb_skeleton_name"] = sk["name"]
    arm_obj["pb_bone_count"] = len(bones)
    arm_obj["pb_rest_local_json"] = json.dumps(rest_local_map)
    return arm_obj


def _get_rest_local_matrices(Matrix, arm_obj, sk_override: Optional[dict] = None) -> Dict[str, object]:
    if sk_override is not None:
        return {b["name"]: Matrix(row16_to_col4(b["local_matrix"])) for b in sk_override["bones"]}
    raw = arm_obj.get("pb_rest_local_json")
    if raw:
        data = json.loads(raw)
        return {k: Matrix(v) for k, v in data.items()}
    raise RuntimeError("Armature has no 'pb_rest_local_json' property; pass --skeleton-json explicitly.")


def _import_json_to_action_bpy(bpy, Matrix, Quaternion, Vector, arm_obj, json_path: str, fps: int, anim_name_override: Optional[str]):
    with open(json_path, "r", encoding="utf-8-sig") as f:
        doc = json.load(f)

    rest_local = _get_rest_local_matrices(Matrix, arm_obj)
    action_name = anim_name_override or doc.get("name") or "PB_Emote"
    action = bpy.data.actions.new(name=action_name)
    if arm_obj.animation_data is None:
        arm_obj.animation_data_create()
    arm_obj.animation_data.action = action

    duration = float(doc["duration"])
    n_frames = max(1, int(round(duration * fps)) + 1)
    scene = bpy.context.scene
    scene.render.fps = fps
    scene.render.fps_base = 1.0
    scene.frame_start = 1
    scene.frame_end = n_frames

    prev_q: Dict[str, object] = {}
    tracks = doc["tracks"]
    for fi in range(n_frames):
        frame_num = 1 + fi
        t_sec = fi / float(fps)
        for pb in arm_obj.pose.bones:
            td = tracks.get(pb.name)
            if not td or pb.name not in rest_local:
                continue
            m_rest = rest_local[pb.name]
            m_rest_inv = m_rest.inverted()

            tv, rv = _sample_track_at_time(td, t_sec)
            t_vec = Vector(tv) if tv is not None else m_rest.to_translation()
            if rv is not None:
                # APF3 (x,y,z,w) -> Blender Quaternion((w,x,y,z)) directly
                q_bl = Quaternion((rv[3], rv[0], rv[1], rv[2])).normalized()
            else:
                q_bl = m_rest.to_quaternion().normalized()

            m_anim = Matrix.Translation(t_vec) @ q_bl.to_matrix().to_4x4()
            m_basis = m_rest_inv @ m_anim
            loc, rot_q, _ = m_basis.decompose()
            rot_q.normalize()

            pq = prev_q.get(pb.name)
            if pq is not None and pq.dot(rot_q) < 0.0:
                rot_q.negate()
            prev_q[pb.name] = rot_q.copy()

            pb.rotation_quaternion = rot_q
            pb.keyframe_insert(data_path="rotation_quaternion", frame=frame_num)

            if tv is not None or pb.name in DEFAULT_TRANSLATED_BONES:
                pb.location = loc
                pb.keyframe_insert(data_path="location", frame=frame_num)

    # Set linear interpolation for faithful playback against i3Animation2 LINEAR/SLERP
    fcurves = getattr(action, "fcurves", None)
    if fcurves is not None:
        for fc in fcurves:
            for kp in fc.keyframe_points:
                kp.interpolation = "LINEAR"

    print(f"[blender] Imported '{action_name}' ({n_frames} frames @ {fps} FPS, {duration:.4f}s) onto {arm_obj.name}")


def _export_action_to_json_bpy(
    bpy,
    Matrix,
    arm_obj,
    out_json: str,
    fps: int,
    frame_start: Optional[int],
    frame_end: Optional[int],
    anim_name_override: Optional[str],
    anim_path_override: Optional[str],
    keep_all_trans: bool,
    sk_override: Optional[dict] = None,
):
    scene = bpy.context.scene
    f0 = frame_start if frame_start is not None else scene.frame_start
    f1 = frame_end if frame_end is not None else scene.frame_end
    if f1 < f0:
        raise ValueError(f"frame_end ({f1}) < frame_start ({f0})")
    n_frames = f1 - f0 + 1
    fixed_time = 1.0 / float(fps)
    duration = (n_frames - 1) * fixed_time

    rest_local = _get_rest_local_matrices(Matrix, arm_obj, sk_override)
    emote_bone_names = [pb.name for pb in arm_obj.pose.bones if pb.name in rest_local]
    # Keep 43 emote bones if exporting from a 63-bone rig
    if sk_override is not None:
        used = {b["name"] for b in sk_override["bones"] if b.get("used_by_emote", False)}
        emote_bone_names = [bn for bn in emote_bone_names if bn in used]

    samples_t: Dict[str, List[List[float]]] = {bn: [] for bn in emote_bone_names}
    samples_r: Dict[str, List[List[float]]] = {bn: [] for bn in emote_bone_names}
    prev_q: Dict[str, object] = {}

    for fnum in range(f0, f1 + 1):
        scene.frame_set(fnum)
        for bn in emote_bone_names:
            pb = arm_obj.pose.bones[bn]
            m_anim = rest_local[bn] @ pb.matrix_basis
            tv = m_anim.to_translation()
            qb = m_anim.to_quaternion().normalized()
            pq = prev_q.get(bn)
            if pq is not None and pq.dot(qb) < 0.0:
                qb.negate()
            prev_q[bn] = qb.copy()
            samples_t[bn].append([float(tv.x), float(tv.y), float(tv.z)])
            samples_r[bn].append([float(qb.x), float(qb.y), float(qb.z), float(qb.w)])

    tracks_out: Dict[str, dict] = {}
    for bn in emote_bone_names:
        rest_t = rest_local[bn].to_translation()
        t_list = samples_t[bn]
        r_list = samples_r[bn]

        max_t_dev = max(
            math.sqrt((v[0] - rest_t.x) ** 2 + (v[1] - rest_t.y) ** 2 + (v[2] - rest_t.z) ** 2)
            for v in t_list
        )
        include_t = keep_all_trans or (bn in DEFAULT_TRANSLATED_BONES) or (max_t_dev > 1e-4)

        q0 = r_list[0]
        is_const_r = all(abs(sum(q[k] * q0[k] for k in range(4))) >= 1.0 - 1e-6 for q in r_list)
        if is_const_r:
            r_out = [q0]
        else:
            r_out = r_list

        if include_t:
            t0 = t_list[0]
            is_const_t = all(
                max(abs(v[k] - t0[k]) for k in range(3)) < 1e-6 for v in t_list
            )
            t_out = [t0] if is_const_t else t_list
        else:
            is_const_t = True
            t_out = None

        flags = 0x02  # HasR
        if is_const_r:
            flags |= 0x20
        if include_t:
            flags |= 0x01
            if is_const_t:
                flags |= 0x10

        tracks_out[bn] = {
            "flags": flags,
            "flags_hex": f"0x{flags:02X}",
            "key_count": n_frames,
            "fixed_time": fixed_time,
            "duration": duration,
            "const_t": is_const_t,
            "const_r": is_const_r,
            "const_s": False,
            "times": None,
            "translations": t_out,
            "rotations_xyzw": r_out,
            "scales": None,
        }

    act = arm_obj.animation_data.action if arm_obj.animation_data else None
    aname = anim_name_override or (act.name if act else "Custom_Emote")
    rig_folder = "swat_female" if "female" in arm_obj.name.lower() else "swat_male"
    apath = anim_path_override or f"chara/{rig_folder}/emote/{aname}.i3a"
    doc = {
        "format": "pb_emote_apf3_anim_v1",
        "path": apath,
        "name": aname,
        "entry_version": 1,
        "bone_count": len(emote_bone_names),
        "bone_order": emote_bone_names,
        "duration": duration,
        "fps_hint": float(fps),
        "coordinate_system": "Right-Handed Z-Up (+X Right, +Y Forward, +Z Up), quaternion xyzw, M_bl = M_i3^T",
        "tracks": tracks_out,
    }
    os.makedirs(os.path.dirname(os.path.abspath(out_json)), exist_ok=True)
    with open(out_json, "w", encoding="utf-8") as f:
        json.dump(doc, f, indent=2)
    print(f"[blender] Exported '{aname}' ({len(emote_bone_names)} bones, {n_frames} frames, {duration:.4f}s) -> {out_json}")


def main() -> int:
    args = parse_args(sys.argv)
    if args.selftest_math:
        return _run_selftest_math(args)

    try:
        import bpy  # type: ignore
        from mathutils import Matrix, Quaternion, Vector  # type: ignore
    except ImportError as exc:
        print(
            "ERROR: 'bpy' module not found. Run this script inside Blender 4.x:\n"
            "  blender --background --python build_pb_rig_blender.py -- --rig male --save-blend SWAT_Male_Rig.blend\n"
            "Or run pure-Python math check with --selftest-math.",
            file=sys.stderr,
        )
        print(f"Detail: {exc}", file=sys.stderr)
        return 1

    if args.clear_scene:
        bpy.ops.wm.read_factory_settings(use_empty=True)

    # Export-only mode if --export-json and existing armature present without rebuilding
    sk_override = None
    if args.skeleton_json:
        sk_override, _ = load_skeleton(args.skeleton_json, use_43_only=False)

    arm_obj = None
    if args.armature and args.armature in bpy.data.objects:
        arm_obj = bpy.data.objects[args.armature]
        if args.export_json and not args.import_json:
            _export_action_to_json_bpy(
                bpy, Matrix, arm_obj, args.export_json, args.fps,
                args.frame_start, args.frame_end, args.anim_name, args.anim_path,
                args.keep_all_trans, sk_override,
            )
            return 0

    rigs_to_build: List[Tuple[str, str]] = []
    if args.skeleton_json:
        lbl = os.path.splitext(os.path.basename(args.skeleton_json))[0].replace("_skeleton", "")
        rigs_to_build.append((f"PB_{lbl}_Rig", args.skeleton_json))
    elif args.rig == "male":
        rigs_to_build.append(("PB_SWAT_Male_Rig", DEFAULT_MALE_SKEL))
    elif args.rig == "female":
        rigs_to_build.append(("PB_SWAT_Female_Rig", DEFAULT_FEMALE_SKEL))
    else:
        rigs_to_build.append(("PB_SWAT_Male_Rig", DEFAULT_MALE_SKEL))
        rigs_to_build.append(("PB_SWAT_Female_Rig", DEFAULT_FEMALE_SKEL))

    last_arm = arm_obj
    for idx, (rname, spath) in enumerate(rigs_to_build):
        sk, bones = load_skeleton(spath, use_43_only=(args.bones == 43))
        obj = _build_armature_bpy(bpy, Matrix, sk, bones, rname)
        if args.rig == "both" and idx == 1:
            obj.location.x = 1.2
        last_arm = obj
        print(f"[blender] Built Armature '{rname}' with {len(bones)} bones from {spath}")

    if args.import_json and last_arm is not None:
        _import_json_to_action_bpy(bpy, Matrix, Quaternion, Vector, last_arm, args.import_json, args.fps, args.anim_name)

    if args.export_json and last_arm is not None:
        _export_action_to_json_bpy(
            bpy, Matrix, last_arm, args.export_json, args.fps,
            args.frame_start, args.frame_end, args.anim_name, args.anim_path,
            args.keep_all_trans, sk_override,
        )

    if args.save_blend:
        os.makedirs(os.path.dirname(os.path.abspath(args.save_blend)), exist_ok=True)
        bpy.ops.wm.save_as_mainfile(filepath=os.path.abspath(args.save_blend))
        print(f"[blender] Saved .blend -> {args.save_blend}")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
