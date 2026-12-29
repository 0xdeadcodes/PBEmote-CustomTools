#!/usr/bin/env python3
r"""
retarget_mocap_to_pb.py — Production Mocap (.GLB / .GLTF / .BVH) -> Point Blank 43-Bone Rig Retargeter
Built for Blender 5.3.1 + vid2anim (DWPose WholeBody) + PBEmoteStudio.

Pipeline:
  1. Import vid2anim animated .glb/.gltf (e.g. ybot_animated.glb / eve_animated.glb) OR standard .bvh.
  2. Auto-detect source armature, active action, FPS, scale (m vs cm), and facing direction -> normalize to Z-Up +Y Forward.
  3. Build exact 43-bone PB_SWAT_Male_Rig from SWAT_Male_skeleton.json (+ skinned preview mannequin for QA video).
  4. Map all 43 PB bones via pb_mocap_bone_map.json; explicitly discard Ring/Pinky/4th-phalanx/End bones safely.
  5. Rest-pose-invariant 2-axis anatomical frame calibration (Mixamo T-Pose / A-Pose -> PB Combat A-Pose with bent elbows).
  6. Sub-frame resample to exact 19.0000s @ 30 FPS (frames 1..571).
  7. Cleanup passes:
       - Leg-ratio scaled Root Motion (keeps live floor travel, soft arena radius cap, exact loop return drift = 0.0000m)
       - Automatic planted-foot detection + 2-Bone Leg IK anti-foot-sliding lock
       - Strict Floor Safety Guard (MIN_TOE_Z >= 0.0002 m across all 571 frames)
       - Optional gentle finger/hand gesture readability boost (--gesture-boost 0.0 default = pure mocap)
  8. Bake cleanly into Blender 5.3.1 Action "Cupid_Dance" (channelbag API, quaternion continuity, fake user).
  9. Export isolated artifacts (NEVER overwrites Custom\ or emote_cupid_v2\):
       - <out_dir>/cupid_mocap_retargeted.blend
       - <out_dir>/Cupid_Dance_mocap.json  (APF3-compatible for PBEmoteStudio)
       - <out_dir>/cupid_mocap_qa.json
       - <out_dir>/cupid_mocap_preview_19s.mp4 (when --render-preview is enabled)
       - <out_dir>/cupid_mocap_10gestures_sheet.png (when --render-preview is enabled)

Usage:
  blender --background --factory-startup --python retarget_mocap_to_pb.py -- \
    --input "path/to/mocap_dwpose_ybot.glb" \
    --skeleton-json "path/to/SWAT_Male_skeleton.json" \
    --out-dir "./out_mocap" \
    --render-preview
"""

from __future__ import annotations

import argparse
import json
import math
import os
import sys
import time
from typing import Dict, List, Optional, Tuple

import bpy
import bmesh
from mathutils import Euler, Matrix, Quaternion, Vector
from bpy_extras import anim_utils

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
DEFAULT_BONE_MAP = os.path.join(SCRIPT_DIR, "pb_mocap_bone_map.json")
DEFAULT_SKEL_PATH = os.path.join(SCRIPT_DIR, "SWAT_Male_skeleton.json")

if SCRIPT_DIR not in sys.path:
    sys.path.insert(0, SCRIPT_DIR)
import build_pb_rig_blender as pb_rig


# ---------------------------------------------------------------------------
# CLI & Math Utilities
# ---------------------------------------------------------------------------
def parse_args(argv: List[str]) -> argparse.Namespace:
    if "--" in argv:
        argv = argv[argv.index("--") + 1 :]
    else:
        argv = []
    p = argparse.ArgumentParser(description="Retarget vid2anim GLB/BVH mocap onto PB_SWAT_Male_Rig (43 bones)")
    p.add_argument("--input", "-i", required=True, help="Path to input .glb, .gltf, or .bvh mocap file")
    p.add_argument("--out-dir", "-o", default=SCRIPT_DIR, help="Isolated output directory (default: emote_cupid_mocap)")
    p.add_argument("--bone-map", default=DEFAULT_BONE_MAP, help="Path to pb_mocap_bone_map.json")
    p.add_argument("--skeleton-json", default=DEFAULT_SKEL_PATH, help="Path to SWAT_Male_skeleton.json")
    p.add_argument("--action-name", default="Cupid_Dance", help="Output Blender Action & APF3 clip name")
    p.add_argument("--prefix", default="cupid_mocap", help="Filename prefix for outputs")
    p.add_argument("--fps", type=int, default=30, help="Target FPS (PB standard = 30)")
    p.add_argument("--duration", type=float, default=19.0, help="Target duration in seconds (default 19.0 -> 571 frames)")
    p.add_argument("--trim-start", type=float, default=0.0, help="Source trim start time in seconds")
    p.add_argument("--trim-end", type=float, default=-1.0, help="Source trim end time in seconds (-1 = full clip)")
    p.add_argument("--time-mode", choices=["fit", "realtime"], default="fit",
                   help="'fit' resamples selected source span to exact 19.0s; 'realtime' plays 1:1 and pads/trims")
    p.add_argument("--max-radius", type=float, default=0.75, help="Soft max horizontal root excursion radius in meters")
    p.add_argument("--loop-blend", type=int, default=15, help="Frames at end of clip to blend smoothly back to frame 1")
    p.add_argument("--no-loop", action="store_true", help="Disable loop seam closure (keep raw end pose)")
    p.add_argument("--no-foot-lock", action="store_true", help="Disable 2-bone IK planted-foot anti-sliding cleanup")
    p.add_argument("--foot-height-tol", type=float, default=0.048, help="Max toe height (m) for planted foot detection")
    p.add_argument("--foot-vel-tol", type=float, default=0.022, help="Max toe XY speed (m/frame) for planted foot detection")
    p.add_argument("--smooth-passes", type=int, default=1, help="Gaussian smoothing passes on retargeted rotations (0=raw)")
    p.add_argument("--root-scale-mult", type=float, default=1.0, help="Additional multiplier on horizontal root motion")
    p.add_argument("--keep-source", action="store_true", help="Keep imported source armature hidden in saved .blend")
    p.add_argument("--render-preview", action="store_true", help="Render 19s Workbench MP4 + 10-gesture contact sheet")
    return p.parse_args(argv)


def clamp(v: float, lo: float, hi: float) -> float:
    return max(lo, min(hi, v))


def smoothstep(t: float) -> float:
    t = clamp(t, 0.0, 1.0)
    return t * t * (3.0 - 2.0 * t)


def orthonormal_frame_from_primary_secondary(primary: Vector, secondary: Vector) -> Matrix:
    """Right-handed 3x3 matrix with column 0 = primary, column 1 = ortho(secondary), column 2 = c0 x c1."""
    x = primary.normalized() if primary.length > 1e-6 else Vector((1.0, 0.0, 0.0))
    y = secondary - x * secondary.dot(x)
    if y.length < 1e-5:
        fb = Vector((0.0, 1.0, 0.0)) if abs(x.y) < 0.9 else Vector((0.0, 0.0, 1.0))
        y = fb - x * fb.dot(x)
    y.normalize()
    z = x.cross(y).normalized()
    y = z.cross(x).normalized()
    return Matrix((
        (x.x, y.x, z.x),
        (x.y, y.y, z.y),
        (x.z, y.z, z.z),
    ))


def solve_2bone_ik(root_pos: Vector, target_pos: Vector, len1: float, len2: float, pole_dir: Vector) -> Tuple[Vector, Vector]:
    to_tgt = target_pos - root_pos
    dist = to_tgt.length
    max_reach = (len1 + len2) * 0.996
    min_reach = abs(len1 - len2) + 0.015
    if dist < 1e-6:
        dir_v = Vector((0.0, 0.0, -1.0))
        dist = min_reach
    else:
        dir_v = to_tgt / dist
    clamped_dist = clamp(dist, min_reach, max_reach)
    end_pos = root_pos + dir_v * clamped_dist

    cos_a = clamp((len1 * len1 + clamped_dist * clamped_dist - len2 * len2) / (2.0 * len1 * clamped_dist), -1.0, 1.0)
    ang_a = math.acos(cos_a)

    pole = pole_dir - dir_v * pole_dir.dot(dir_v)
    if pole.length < 1e-5:
        fb = Vector((0.0, 1.0, 0.0)) if abs(dir_v.y) < 0.9 else Vector((1.0, 0.0, 0.0))
        pole = fb - dir_v * fb.dot(dir_v)
    pole.normalize()

    mid_pos = root_pos + (dir_v * math.cos(ang_a) + pole * math.sin(ang_a)) * len1
    return mid_pos, end_pos


def basis_from_x_and_hint(x_axis: Vector, hint_axis: Vector, hint_is_y: bool = True) -> Matrix:
    x = x_axis.normalized()
    h = hint_axis - x * hint_axis.dot(x)
    if h.length < 1e-5:
        fb = Vector((0.0, 0.0, 1.0)) if abs(x.z) < 0.9 else Vector((0.0, 1.0, 0.0))
        h = fb - x * fb.dot(x)
    h.normalize()
    if hint_is_y:
        y = h
        z = x.cross(y).normalized()
        y = z.cross(x).normalized()
    else:
        z = h
        y = z.cross(x).normalized()
        z = x.cross(y).normalized()
    return Matrix((
        (x.x, y.x, z.x),
        (x.y, y.y, z.y),
        (x.z, y.z, z.z),
    ))


def smooth_quat_series(quats: List[Quaternion], passes: int = 1) -> List[Quaternion]:
    if passes <= 0 or len(quats) < 3:
        return quats
    cur = [q.copy() for q in quats]
    # Ensure hemisphere continuity first
    for i in range(1, len(cur)):
        if cur[i - 1].dot(cur[i]) < 0.0:
            cur[i].negate()
    for _ in range(passes):
        nxt = [cur[0].copy()]
        for i in range(1, len(cur) - 1):
            w0, w1, w2 = 0.22, 0.56, 0.22
            q0, q1, q2 = cur[i - 1], cur[i], cur[i + 1]
            if q1.dot(q0) < 0.0:
                q0 = -q0
            if q1.dot(q2) < 0.0:
                q2 = -q2
            q = Quaternion((
                w0 * q0.w + w1 * q1.w + w2 * q2.w,
                w0 * q0.x + w1 * q1.x + w2 * q2.x,
                w0 * q0.y + w1 * q1.y + w2 * q2.y,
                w0 * q0.z + w1 * q1.z + w2 * q2.z,
            )).normalized()
            nxt.append(q)
        nxt.append(cur[-1].copy())
        cur = nxt
    return cur


# ---------------------------------------------------------------------------
# Source Import & Bone Mapping Resolver
# ---------------------------------------------------------------------------
def clear_scene():
    for obj in list(bpy.data.objects):
        bpy.data.objects.remove(obj, do_unlink=True)
    for attr in ("actions", "armatures", "meshes", "materials", "lights", "cameras", "worlds"):
        col = getattr(bpy.data, attr)
        for item in list(col):
            try:
                col.remove(item)
            except Exception:
                pass


def import_mocap_source(filepath: str) -> Tuple[bpy.types.Object, float, float, float, str]:
    ext = os.path.splitext(filepath)[1].lower()
    before_objs = set(bpy.data.objects)
    before_acts = set(bpy.data.actions)

    if ext in (".glb", ".gltf"):
        bpy.ops.import_scene.gltf(filepath=filepath)
        src_format = "GLB/GLTF"
    elif ext == ".bvh":
        bpy.ops.import_anim.bvh(
            filepath=filepath,
            axis_forward='-Z',
            axis_up='Y',
            global_scale=1.0,
            use_fps_scale=False,
            update_scene_fps=True,
            update_scene_duration=True,
        )
        src_format = "BVH"
    else:
        raise ValueError(f"Unsupported mocap extension '{ext}'. Expected .glb, .gltf, or .bvh.")

    new_objs = [o for o in bpy.data.objects if o not in before_objs]
    arms = [o for o in new_objs if o.type == 'ARMATURE']
    if not arms:
        arms = [o for o in bpy.data.objects if o.type == 'ARMATURE']
    if not arms:
        raise RuntimeError(f"No Armature object found inside {filepath}")
    # Pick armature with the most bones
    src_arm = max(arms, key=lambda a: len(a.data.bones))

    # Ensure active action is bound
    if src_arm.animation_data is None or src_arm.animation_data.action is None:
        new_acts = [a for a in bpy.data.actions if a not in before_acts]
        if new_acts:
            if src_arm.animation_data is None:
                src_arm.animation_data_create()
            src_arm.animation_data.action = new_acts[0]
            if new_acts[0].slots:
                src_arm.animation_data.action_slot = new_acts[0].slots[0]

    src_fps = float(bpy.context.scene.render.fps) / max(1e-6, float(bpy.context.scene.render.fps_base))
    f0, f1 = 1.0, 1.0
    if src_arm.animation_data and src_arm.animation_data.action:
        act = src_arm.animation_data.action
        fr = act.frame_range
        f0, f1 = float(fr[0]), float(fr[1])
        # Verify keyframes exist via Blender 5.x channelbag
        slot = src_arm.animation_data.action_slot
        if slot is None and act.slots:
            slot = act.slots[0]
            src_arm.animation_data.action_slot = slot
        if slot is not None:
            bag = anim_utils.action_get_channelbag_for_slot(act, slot)
            if bag and len(bag.fcurves) > 0:
                xs = [kp.co.x for fc in bag.fcurves for kp in fc.keyframe_points]
                if xs:
                    f0, f1 = min(xs), max(xs)

    if f1 <= f0:
        print("[WARN] Source armature has <= 1 animated frame (static or stub BVH!).")

    return src_arm, src_fps, f0, f1, src_format


def resolve_bone_mapping(src_arm: bpy.types.Object, map_doc: dict) -> Tuple[Dict[str, str], List[str], List[str], List[str]]:
    """Returns (pb_to_src, mapped_fingers, discarded_src_bones, unmapped_pb_bones)."""
    src_bones = [b.name for b in src_arm.data.bones]
    src_by_lower = {b.lower(): b for b in src_bones}
    src_by_norm = {b.lower().replace("mixamorig:", "").replace("mixamorig_", "").replace(" ", "").replace("_", "").replace(".", ""): b for b in src_bones}

    pb_to_src: Dict[str, str] = {}
    used_src = set()
    unmapped_pb: List[str] = []

    for pb_name, aliases in map_doc["pb_to_source_aliases"].items():
        if aliases and aliases[0].startswith("__"):
            continue  # Special PB control bone (Root, IK, Pivot)
        matched = None
        for al in aliases:
            if al in src_bones:
                matched = al
                break
            if al.lower() in src_by_lower:
                matched = src_by_lower[al.lower()]
                break
        if matched is None:
            for al in aliases:
                n = al.lower().replace("mixamorig:", "").replace("mixamorig_", "").replace(" ", "").replace("_", "").replace(".", "")
                if n in src_by_norm:
                    matched = src_by_norm[n]
                    break
        if matched is not None:
            pb_to_src[pb_name] = matched
            used_src.add(matched)
        else:
            unmapped_pb.append(pb_name)

    discarded_patterns = [p.lower() for p in map_doc.get("discarded_source_patterns", [])]
    discarded_src = []
    for sb in src_bones:
        if sb in used_src:
            continue
        sl = sb.lower()
        if any(pat in sl for pat in discarded_patterns):
            discarded_src.append(sb)
        else:
            discarded_src.append(sb)

    mapped_fingers = [bn for bn in pb_to_src if any(f in bn for f in ("Thumb", "Index", "Middle"))]
    return pb_to_src, mapped_fingers, discarded_src, unmapped_pb


# ---------------------------------------------------------------------------
# Skinned Preview Mannequin & Studio Stage (for QA Verification Video Only)
# ---------------------------------------------------------------------------
def make_mat(name, rgba, rough=0.55):
    m = bpy.data.materials.new(name)
    m.diffuse_color = rgba
    m.roughness = rough
    if m.node_tree:
        bsdf = m.node_tree.nodes.get("Principled BSDF")
        if bsdf:
            bsdf.inputs["Base Color"].default_value = rgba
            bsdf.inputs["Roughness"].default_value = rough
    return m


def build_preview_mannequin(arm_obj, bones_43, rest_world):
    mat_torso  = make_mat("M_Torso",  (0.24, 0.30, 0.42, 1.0), 0.60)
    mat_pants  = make_mat("M_Pants",  (0.16, 0.20, 0.28, 1.0), 0.65)
    mat_skin   = make_mat("M_Skin",   (0.94, 0.78, 0.68, 1.0), 0.48)
    mat_palm   = make_mat("M_Palm",   (0.99, 0.56, 0.66, 1.0), 0.42)
    mat_accent = make_mat("M_Accent", (0.96, 0.32, 0.56, 1.0), 0.38)
    mat_shoe   = make_mat("M_Shoe",   (0.14, 0.14, 0.18, 1.0), 0.50)
    mat_hair   = make_mat("M_Hair",   (0.18, 0.26, 0.48, 1.0), 0.48)

    mesh = bpy.data.meshes.new("PB_Preview_Mannequin_Mesh")
    obj = bpy.data.objects.new("PB_Preview_Mannequin", mesh)
    bpy.context.collection.objects.link(obj)
    for m in (mat_torso, mat_pants, mat_skin, mat_palm, mat_accent, mat_shoe, mat_hair):
        obj.data.materials.append(m)

    bm = bmesh.new()
    deform_layer = bm.verts.layers.deform.new()
    vg_idx = {b["name"]: obj.vertex_groups.new(name=b["name"]).index for b in bones_43}

    def add_box(bname, center_w, size_xyz, rot_w, mat_idx):
        m4 = Matrix.Translation(center_w) @ rot_w.to_4x4() @ Matrix.Diagonal((size_xyz[0], size_xyz[1], size_xyz[2], 1.0))
        res = bmesh.ops.create_cube(bm, size=1.0, matrix=m4)
        gi = vg_idx[bname]
        for v in res["verts"]:
            v[deform_layer][gi] = 1.0
        for f in set(f for v in res["verts"] for f in v.link_faces):
            f.material_index = mat_idx

    def add_cyl(bname, p0, p1, r0, r1, mat_idx, segs=10):
        vec = p1 - p0
        length = vec.length
        if length < 1e-4:
            return
        q = Vector((0.0, 0.0, 1.0)).rotation_difference(vec.normalized())
        m4 = Matrix.Translation((p0 + p1) * 0.5) @ q.to_matrix().to_4x4()
        res = bmesh.ops.create_cone(bm, cap_ends=True, cap_tris=False, segments=segs, radius1=r0, radius2=r1, depth=length, matrix=m4)
        gi = vg_idx[bname]
        for v in res["verts"]:
            v[deform_layer][gi] = 1.0
        for f in set(f for v in res["verts"] for f in v.link_faces):
            f.material_index = mat_idx

    def add_sph(bname, center_w, rad_xyz, mat_idx, u=12, v_seg=8):
        m4 = Matrix.Translation(center_w) @ Matrix.Diagonal((rad_xyz[0], rad_xyz[1], rad_xyz[2], 1.0))
        res = bmesh.ops.create_uvsphere(bm, u_segments=u, v_segments=v_seg, radius=1.0, matrix=m4)
        gi = vg_idx[bname]
        for v in res["verts"]:
            v[deform_layer][gi] = 1.0
        for f in set(f for v in res["verts"] for f in v.link_faces):
            f.material_index = mat_idx

    P = {n: rest_world[n].to_translation() for n in rest_world}
    add_box("Pelvis", P["Pelvis"] + Vector((0, 0, 0.01)), (0.28, 0.17, 0.15), Matrix.Identity(3), 1)
    add_box("Spine1", (P["Spine1"] + P["Spine2"]) * 0.5, (0.25, 0.16, 0.10), Matrix.Identity(3), 0)
    add_box("Spine2", (P["Spine2"] + P["Spine3"]) * 0.5, (0.27, 0.18, 0.16), Matrix.Identity(3), 0)
    add_box("Spine3", (P["Spine3"] + P["Neck"]) * 0.5 + Vector((0, 0.01, 0.01)), (0.33, 0.20, 0.22), Matrix.Identity(3), 0)
    add_box("Spine3", P["Spine3"] + Vector((0, 0.115, 0.10)), (0.14, 0.02, 0.06), Matrix.Identity(3), 4)

    add_cyl("Neck", P["Neck"], P["Head"], 0.052, 0.048, 2, 10)
    head_c = P["Head"] + Vector((0.0, 0.015, 0.085))
    add_sph("Head", head_c, (0.095, 0.105, 0.115), 2, 16, 12)
    add_sph("Head", head_c + Vector((0.0, -0.022, 0.032)), (0.100, 0.105, 0.095), 6, 14, 10)
    add_sph("Head", head_c + Vector((-0.038, 0.095, 0.015)), (0.016, 0.012, 0.014), 5, 8, 6)
    add_sph("Head", head_c + Vector((+0.038, 0.095, 0.015)), (0.016, 0.012, 0.014), 5, 8, 6)
    add_box("Head", head_c + Vector((0.0, 0.102, -0.035)), (0.040, 0.010, 0.012), Matrix.Identity(3), 4)

    for side in ("L", "R"):
        add_cyl(f"{side} Clavicle", P[f"{side} Clavicle"], P[f"{side} UpperArm"], 0.050, 0.056, 0, 10)
        add_cyl(f"{side} UpperArm", P[f"{side} UpperArm"], P[f"{side} Forearm"], 0.055, 0.046, 0, 10)
        add_sph(f"{side} Forearm", P[f"{side} Forearm"], (0.044, 0.044, 0.044), 0, 8, 6)
        add_cyl(f"{side} Forearm", P[f"{side} Forearm"], P[f"{side} Hand"], 0.044, 0.034, 2, 10)
        mh = rest_world[f"{side} Hand"].to_3x3()
        ph = P[f"{side} Hand"]
        add_box(f"{side} Hand", ph + mh @ Vector((0.052, -0.008, 0.0)), (0.092, 0.024, 0.078), mh, 2)
        add_box(f"{side} Hand", ph + mh @ Vector((0.055, +0.010, 0.0)), (0.082, 0.010, 0.068), mh, 3)
        for fname, r_base, mat_f in (("Thumb", 0.014, 3), ("Index", 0.012, 4), ("Middle", 0.011, 2)):
            b1, b2, b3 = f"{side} {fname}1", f"{side} {fname}2", f"{side} {fname}3"
            add_cyl(b1, P[b1], P[b2], r_base, r_base * 0.90, mat_f, 8)
            add_cyl(b2, P[b2], P[b3], r_base * 0.88, r_base * 0.78, mat_f, 8)
            tip_dir = rest_world[b3].to_3x3() @ Vector((0.030, 0.0, 0.0))
            add_cyl(b3, P[b3], P[b3] + tip_dir, r_base * 0.76, r_base * 0.60, mat_f, 8)

    for side in ("L", "R"):
        add_cyl(f"{side} Thigh", P[f"{side} Thigh"], P[f"{side} Calf"], 0.078, 0.058, 1, 12)
        add_sph(f"{side} Calf", P[f"{side} Calf"], (0.055, 0.055, 0.055), 1, 10, 8)
        add_cyl(f"{side} Calf", P[f"{side} Calf"], P[f"{side} Foot"], 0.056, 0.040, 1, 12)
        pf, pt = P[f"{side} Foot"], P[f"{side} Toe"]
        add_box(f"{side} Foot", Vector((pf.x, (pf.y + pt.y) * 0.5 - 0.015, 0.048)), (0.092, 0.145, 0.090), Matrix.Identity(3), 5)
        add_box(f"{side} Toe", Vector((pt.x, pt.y + 0.042, 0.028)), (0.088, 0.095, 0.054), Matrix.Identity(3), 4)

    bm.to_mesh(mesh)
    bm.free()
    mod = obj.modifiers.new(name="Armature", type='ARMATURE')
    mod.object = arm_obj
    return obj


def build_stage_and_camera(scene):
    bm = bmesh.new()
    bmesh.ops.create_grid(bm, x_segments=1, y_segments=1, size=3.5, matrix=Matrix.Translation((0, 0.2, -0.002)))
    m_fl = bpy.data.meshes.new("Stage_Floor_Mesh")
    bm.to_mesh(m_fl); bm.free()
    fl = bpy.data.objects.new("Stage_Floor", m_fl)
    bpy.context.collection.objects.link(fl)
    fl.data.materials.append(make_mat("M_Floor", (0.14, 0.16, 0.22, 1.0), 0.85))

    bm2 = bmesh.new()
    def add_bar(p0, p1, w=0.012):
        d = p1 - p0
        if d.length < 1e-4: return
        ang = math.atan2(d.y, d.x)
        m4 = Matrix.Translation((p0 + p1) * 0.5) @ Matrix.Rotation(ang, 4, 'Z') @ Matrix.Diagonal((d.length, w, 0.003, 1.0))
        bmesh.ops.create_cube(bm2, size=1.0, matrix=m4)
    add_bar(Vector((-1.5, 0.0, 0.001)), Vector((1.5, 0.0, 0.001)), 0.016)
    add_bar(Vector((0.0, -1.2, 0.001)), Vector((0.0, 1.5, 0.001)), 0.016)
    for r, w in ((0.5, 0.010), (1.0, 0.015)):
        for k in range(48):
            a0, a1 = 2 * math.pi * k / 48, 2 * math.pi * (k + 1) / 48
            add_bar(Vector((r * math.cos(a0), r * math.sin(a0), 0.0015)),
                    Vector((r * math.cos(a1), r * math.sin(a1), 0.0015)), w)
    m_mk = bpy.data.meshes.new("Stage_Markers_Mesh")
    bm2.to_mesh(m_mk); bm2.free()
    mk = bpy.data.objects.new("Stage_Markers", m_mk)
    bpy.context.collection.objects.link(mk)
    mk.data.materials.append(make_mat("M_Marker", (0.36, 0.78, 0.96, 1.0), 0.4))

    cam_data = bpy.data.cameras.new("Emote_Camera")
    cam_data.lens = 42.0
    cam_obj = bpy.data.objects.new("Emote_Camera", cam_data)
    bpy.context.collection.objects.link(cam_obj)
    cam_pos = Vector((0.0, 3.85, 1.24))
    cam_tgt = Vector((0.0, 0.15, 0.94))
    cam_obj.location = cam_pos
    cam_obj.rotation_euler = (cam_tgt - cam_pos).to_track_quat('-Z', 'Y').to_euler()
    scene.camera = cam_obj

    world = bpy.data.worlds.new("Emote_World")
    world.color = (0.10, 0.11, 0.16)
    scene.world = world
    return cam_pos


# ---------------------------------------------------------------------------
# Core Retargeting Engine (Rest-Pose Invariant + Cleanup)
# ---------------------------------------------------------------------------
def main() -> int:
    t_start = time.perf_counter()
    args = parse_args(sys.argv)
    os.makedirs(args.out_dir, exist_ok=True)

    with open(args.bone_map, "r", encoding="utf-8") as f:
        map_doc = json.load(f)

    clear_scene()
    scene = bpy.context.scene
    scene.unit_settings.system = 'METRIC'
    scene.unit_settings.scale_length = 1.0

    # 1. Import source mocap (.glb / .gltf / .bvh)
    src_arm, src_fps, src_f0, src_f1, src_format = import_mocap_source(args.input)
    pb_to_src, mapped_fingers, discarded_src, unmapped_pb = resolve_bone_mapping(src_arm, map_doc)

    if "Pelvis" not in pb_to_src:
        raise RuntimeError(f"Source armature '{src_arm.name}' missing Hips/Pelvis bone! Bones: {[b.name for b in src_arm.data.bones]}")

    # 2. Build authentic 43-bone PB_SWAT_Male_Rig
    sk_43, bones_43 = pb_rig.load_skeleton(args.skeleton_json, use_43_only=True)
    pb_arm = pb_rig._build_armature_bpy(bpy, Matrix, sk_43, bones_43, "PB_SWAT_Male_Rig")
    by_idx = {b["index"]: b for b in bones_43}
    pb_rest_world = {b["name"]: Matrix(pb_rig.row16_to_col4(b["world_matrix"])) for b in bones_43}
    pb_rest_local = {b["name"]: Matrix(pb_rig.row16_to_col4(b["local_matrix"])) for b in bones_43}
    pb_parent = {b["name"]: (by_idx[b["parent"]]["name"] if b["parent"] >= 0 else None) for b in bones_43}

    # Precompute PB bone lengths
    def pb_len(a: str, b: str) -> float:
        return (pb_rest_world[b].to_translation() - pb_rest_world[a].to_translation()).length

    PB_LEN_THIGH = pb_len("L Thigh", "L Calf")
    PB_LEN_CALF  = pb_len("L Calf", "L Foot")
    PB_LEG_LEN   = PB_LEN_THIGH + PB_LEN_CALF
    PB_REST_ROOT_Z = pb_rest_world["Root"].to_translation().z
    PB_REST_ANKLE_Z = pb_rest_world["L Foot"].to_translation().z

    # 3. Inspect Source Rest Pose (Scale + Facing Direction Normalization -> Blender Z-Up +Y Forward)
    src_mw = src_arm.matrix_world.copy()
    def src_rest_mat_raw(sb: str) -> Matrix:
        return src_mw @ src_arm.data.bones[sb].matrix_local

    def src_rest_pos_raw(sb: str) -> Vector:
        return src_rest_mat_raw(sb).to_translation()

    # Detect BVH cm -> m scale
    src_hips_rest_raw = src_rest_pos_raw(pb_to_src["Pelvis"])
    src_pos_scale = 1.0
    if "L Thigh" in pb_to_src and "L Calf" in pb_to_src and "L Foot" in pb_to_src:
        raw_leg = (src_rest_pos_raw(pb_to_src["L Calf"]) - src_rest_pos_raw(pb_to_src["L Thigh"])).length + \
                  (src_rest_pos_raw(pb_to_src["L Foot"]) - src_rest_pos_raw(pb_to_src["L Calf"])).length
    else:
        raw_leg = abs(src_hips_rest_raw.z)
    if raw_leg > 5.0:
        src_pos_scale = 0.01  # Centimeters -> meters
        raw_leg *= 0.01

    leg_scale = (PB_LEG_LEN / max(0.15, raw_leg)) if raw_leg > 0.15 else 1.0

    # Auto-detect source character forward facing in Z-Up using R_Shoulder - L_Shoulder (fallback: R_Thigh - L_Thigh)
    if "R UpperArm" in pb_to_src and "L UpperArm" in pb_to_src:
        v_right = src_rest_pos_raw(pb_to_src["R UpperArm"]) - src_rest_pos_raw(pb_to_src["L UpperArm"])
    elif "R Thigh" in pb_to_src and "L Thigh" in pb_to_src:
        v_right = src_rest_pos_raw(pb_to_src["R Thigh"]) - src_rest_pos_raw(pb_to_src["L Thigh"])
    else:
        v_right = Vector((1.0, 0.0, 0.0))
    v_right_xy = Vector((v_right.x, v_right.y, 0.0))
    if v_right_xy.length < 1e-4:
        v_right_xy = Vector((1.0, 0.0, 0.0))
    else:
        v_right_xy.normalize()
    v_fwd_src = Vector((0.0, 0.0, 1.0)).cross(v_right_xy).normalized()
    # Snap facing alignment to exact 90-degree multiple so +Y forward & +X right match PB_SWAT_Male_Rig
    raw_yaw = math.atan2(v_fwd_src.x, v_fwd_src.y)  # angle from +Y clockwise
    snapped_yaw_deg = round(math.degrees(raw_yaw) / 90.0) * 90.0
    R_align_w = Matrix.Rotation(math.radians(snapped_yaw_deg), 3, 'Z')

    def src_rest_pos(pb_name: str) -> Vector:
        return R_align_w @ (src_rest_pos_raw(pb_to_src[pb_name]) * src_pos_scale)

    def src_rest_rot(pb_name: str) -> Matrix:
        return (R_align_w @ src_rest_mat_raw(pb_to_src[pb_name]).to_3x3()).normalized()

    # 4. Compute Rest-Pose-Invariant Anatomical Frame Calibration Q_align[pb_name]
    #    Q_align rotates PB's rest bone orientation INTO the source's rest pose orientation (e.g. PB Combat A-Pose -> Mixamo T-Pose).
    #    Then at runtime: R_tgt_world(t) = (R_src_world(t) @ R_src_rest.T) @ Q_align @ R_tgt_rest
    PB_CHILD_AIM = {
        "Spine1": "Spine2", "Spine2": "Spine3", "Spine3": "Neck", "Neck": "Head",
        "L Clavicle": "L UpperArm", "L UpperArm": "L Forearm", "L Forearm": "L Hand", "L Hand": "L Middle1",
        "R Clavicle": "R UpperArm", "R UpperArm": "R Forearm", "R Forearm": "R Hand", "R Hand": "R Middle1",
        "L Thumb1": "L Thumb2", "L Thumb2": "L Thumb3",
        "L Index1": "L Index2", "L Index2": "L Index3",
        "L Middle1": "L Middle2", "L Middle2": "L Middle3",
        "R Thumb1": "R Thumb2", "R Thumb2": "R Thumb3",
        "R Index1": "R Index2", "R Index2": "R Index3",
        "R Middle1": "R Middle2", "R Middle2": "R Middle3",
        "L Thigh": "L Calf", "L Calf": "L Foot", "L Foot": "L Toe",
        "R Thigh": "R Calf", "R Calf": "R Foot", "R Foot": "R Toe",
    }

    def get_bone_anatomical_frame(is_src: bool, bn: str) -> Optional[Matrix]:
        def pos(name: str) -> Optional[Vector]:
            if is_src:
                return src_rest_pos(name) if name in pb_to_src else None
            return pb_rest_world[name].to_translation() if name in pb_rest_world else None

        p0 = pos(bn)
        if p0 is None:
            return None

        # Pelvis / Spine / Neck / Head: up + lateral (+X)
        if bn in ("Pelvis", "Spine1", "Spine2", "Spine3", "Neck", "Head"):
            up_v = Vector((0.0, 0.0, 1.0))
            if bn in PB_CHILD_AIM:
                pc = pos(PB_CHILD_AIM[bn])
                if pc is not None and (pc - p0).length > 1e-4:
                    up_v = (pc - p0).normalized()
            lat_v = Vector((1.0, 0.0, 0.0))
            pr, pl = pos("R UpperArm"), pos("L UpperArm")
            if pr is not None and pl is not None and (pr - pl).length > 1e-4:
                lat_v = (pr - pl).normalized()
            return orthonormal_frame_from_primary_secondary(up_v, lat_v)

        # Legs: down + forward (+Y)
        if bn in ("L Thigh", "L Calf", "R Thigh", "R Calf"):
            pc = pos(PB_CHILD_AIM[bn])
            if pc is None or (pc - p0).length < 1e-4:
                return None
            return orthonormal_frame_from_primary_secondary((pc - p0).normalized(), Vector((0.0, 1.0, 0.0)))

        # Feet & Toes: forward + up (+Z)
        if bn in ("L Foot", "R Foot", "L Toe", "R Toe"):
            side = bn[0]
            pf, pt = pos(f"{side} Foot"), pos(f"{side} Toe")
            if pf is not None and pt is not None and (pt - pf).length > 1e-4:
                aim = Vector((pt.x - pf.x, pt.y - pf.y, 0.0))
                if aim.length < 1e-4:
                    aim = Vector((0.0, 1.0, 0.0))
                return orthonormal_frame_from_primary_secondary(aim.normalized(), Vector((0.0, 0.0, 1.0)))
            return orthonormal_frame_from_primary_secondary(Vector((0.0, 1.0, 0.0)), Vector((0.0, 0.0, 1.0)))

        # Clavicle & UpperArm: aim + up (+Z)
        if bn in ("L Clavicle", "R Clavicle", "L UpperArm", "R UpperArm"):
            pc = pos(PB_CHILD_AIM[bn])
            if pc is None or (pc - p0).length < 1e-4:
                return None
            return orthonormal_frame_from_primary_secondary((pc - p0).normalized(), Vector((0.0, 0.0, 1.0)))

        # Forearm & Hand: aim + thumb-side vector (aligns palm pronation between Mixamo T-Pose & PB Combat A-Pose!)
        if bn in ("L Forearm", "R Forearm", "L Hand", "R Hand"):
            side = bn[0]
            pc = pos(PB_CHILD_AIM[bn])
            if pc is None or (pc - p0).length < 1e-4:
                # Fallback if hand has no mapped finger
                ph, pf = pos(f"{side} Hand"), pos(f"{side} Forearm")
                if ph is not None and pf is not None and (ph - pf).length > 1e-4:
                    aim = (ph - pf).normalized()
                else:
                    return None
            else:
                aim = (pc - p0).normalized()
            pt1, pm1 = pos(f"{side} Thumb1"), pos(f"{side} Middle1")
            pi1 = pos(f"{side} Index1")
            if pt1 is not None and pm1 is not None and (pt1 - pm1).length > 1e-4:
                sec = (pt1 - pm1).normalized()
            elif pi1 is not None and pm1 is not None and (pi1 - pm1).length > 1e-4:
                sec = (pi1 - pm1).normalized()
            else:
                sec = Vector((0.0, 1.0, 0.0))
            return orthonormal_frame_from_primary_secondary(aim, sec)

        # Fingers (Thumb1-3, Index1-3, Middle1-3): phalanx aim + hand palm-thumb axis
        side = bn[0]
        aim = None
        if bn in PB_CHILD_AIM:
            pc = pos(PB_CHILD_AIM[bn])
            if pc is not None and (pc - p0).length > 1e-4:
                aim = (pc - p0).normalized()
        if aim is None:
            # Distal phalanx (*3): inherit parent direction (b2 -> b3)
            p_prev = pos(bn[:-1] + "2")
            if p_prev is not None and (p0 - p_prev).length > 1e-4:
                aim = (p0 - p_prev).normalized()
        if aim is None:
            return None
        pt1, pm1 = pos(f"{side} Thumb1"), pos(f"{side} Middle1")
        sec = (pt1 - pm1).normalized() if (pt1 is not None and pm1 is not None and (pt1 - pm1).length > 1e-4) else Vector((0.0, 0.0, 1.0))
        return orthonormal_frame_from_primary_secondary(aim, sec)

    Q_align: Dict[str, Matrix] = {}
    R_src_rest_map: Dict[str, Matrix] = {}
    for bn in pb_to_src:
        R_src_rest_map[bn] = src_rest_rot(bn)
        f_src = get_bone_anatomical_frame(True, bn)
        f_tgt = get_bone_anatomical_frame(False, bn)
        if f_src is not None and f_tgt is not None:
            Q_align[bn] = f_src @ f_tgt.transposed()
        else:
            Q_align[bn] = Matrix.Identity(3)

    # 5. Compute Exact Resampling Schedule (Target: 19.0000s @ 30 FPS -> 571 frames 1..571)
    tgt_fps = int(args.fps)
    n_frames = int(round(args.duration * tgt_fps)) + 1
    actual_dur = (n_frames - 1) / float(tgt_fps)

    src_dur = max(0.0, (src_f1 - src_f0) / max(1e-6, src_fps))
    t_trim0 = clamp(args.trim_start, 0.0, src_dur)
    t_trim1 = src_dur if args.trim_end < 0.0 else clamp(args.trim_end, t_trim0, src_dur)
    span_sec = max(0.0, t_trim1 - t_trim0)

    sample_src_frames: List[float] = []
    for k in range(n_frames):
        u = k / float(max(1, n_frames - 1))
        if span_sec <= 1e-5:
            sf = src_f0
        elif args.time_mode == "fit":
            sf = src_f0 + (t_trim0 + u * span_sec) * src_fps
        else:
            t_cur = t_trim0 + min(u * actual_dur, span_sec)
            sf = src_f0 + t_cur * src_fps
        sample_src_frames.append(clamp(sf, src_f0, max(src_f0, src_f1)))

    # 6. Sample Source World Rotations & Hips Position Across All 571 Target Frames
    src_hips_name = pb_to_src["Pelvis"]
    src_hips_rest_aligned = src_rest_pos("Pelvis")
    # Compute source standing lowest foot Z in rest pose for accurate ground reference
    src_rest_foot_z = min(
        [src_rest_pos(bn).z for bn in ("L Toe", "R Toe", "L Foot", "R Foot") if bn in pb_to_src] or [0.0]
    )
    src_hips_height_above_ground = max(0.25, src_hips_rest_aligned.z - src_rest_foot_z)

    raw_root_pos: List[Vector] = []
    raw_world_rots: Dict[str, List[Matrix]] = {b["name"]: [] for b in bones_43}

    for k, sf in enumerate(sample_src_frames):
        f_int = int(math.floor(sf))
        f_sub = sf - f_int
        scene.frame_set(f_int, subframe=f_sub)
        bpy.context.view_layer.update()

        # Source hips world position (scaled to PB leg proportions)
        m_hips_w = src_arm.matrix_world @ src_arm.pose.bones[src_hips_name].matrix
        p_hips_w = R_align_w @ (m_hips_w.to_translation() * src_pos_scale)
        # Estimate vertical height relative to source standing hip height
        if k == 0:
            hips_xy_0 = Vector((p_hips_w.x, p_hips_w.y, 0.0))
        dx = (p_hips_w.x - hips_xy_0.x) * leg_scale * args.root_scale_mult
        dy = (p_hips_w.y - hips_xy_0.y) * leg_scale * args.root_scale_mult
        dz = (p_hips_w.z - src_hips_rest_aligned.z) * leg_scale
        raw_root_pos.append(Vector((dx, dy, PB_REST_ROOT_Z + dz)))

        # Compute target world rotation for every mapped PB bone
        frame_W: Dict[str, Matrix] = {}
        for bn, sb in pb_to_src.items():
            m_src_w = src_arm.matrix_world @ src_arm.pose.bones[sb].matrix
            R_src_w = (R_align_w @ m_src_w.to_3x3()).normalized()
            R_delta_w = R_src_w @ R_src_rest_map[bn].transposed()
            R_tgt_w = (R_delta_w @ Q_align[bn] @ pb_rest_world[bn].to_3x3()).normalized()
            frame_W[bn] = R_tgt_w

        # Decompose Root (facing yaw) + Pelvis (residual pitch/roll) cleanly
        R_pel_w = frame_W["Pelvis"]
        # Extract character forward vector from Pelvis world rotation relative to PB rest Pelvis
        R_pel_delta = R_pel_w @ pb_rest_world["Pelvis"].to_3x3().transposed()
        fwd_pel = R_pel_delta @ Vector((0.0, 1.0, 0.0))
        root_yaw = math.atan2(-fwd_pel.x, fwd_pel.y)
        R_root_w = (Matrix.Rotation(root_yaw, 3, 'Z') @ pb_rest_world["Root"].to_3x3()).normalized()
        frame_W["Root"] = R_root_w

        # Fill unmapped bones (IK, Pivot, any missing finger) cleanly from parent * rest_local
        for b in bones_43:
            bn = b["name"]
            if bn in frame_W:
                raw_world_rots[bn].append(frame_W[bn])
            elif bn == "Pivot":
                frame_W[bn] = pb_rest_world["Pivot"].to_3x3().copy()
                raw_world_rots[bn].append(frame_W[bn])
            else:
                pn = pb_parent[bn]
                R_p = frame_W[pn] if pn in frame_W else pb_rest_world[pn].to_3x3()
                frame_W[bn] = (R_p @ pb_rest_local[bn].to_3x3()).normalized()
                raw_world_rots[bn].append(frame_W[bn])

    # 7. Root Motion & Posture Cleanup:
    #    (a) Median-centered Root XY (prevents frame-0 outlier from pushing entire dance -0.52m backward!)
    #    (b) Median Pelvis yaw centering (faces +Y camera cleanly while preserving dynamic mocap turns)
    #    (c) Median Head/Neck upright gaze calibration (removes permanent -30° floor stare from DWPose/Mixamo!)
    #    (d) Frame-0 / end hunch stabilization + Soft Arena Clamp + Smooth Loop Seam
    n_inner0 = min(24, n_frames // 10)
    n_inner1 = max(n_inner0 + 1, n_frames - n_inner0)

    # (a) Re-center Root XY around median dance position shifted gently +0.08m forward (matches FX stage!)
    med_x = sorted(p.x for p in raw_root_pos[n_inner0:n_inner1])[(n_inner1 - n_inner0) // 2]
    med_y = sorted(p.y for p in raw_root_pos[n_inner0:n_inner1])[(n_inner1 - n_inner0) // 2]
    root_pos = [Vector((p.x - med_x, p.y - med_y + 0.08, p.z)) for p in raw_root_pos]

    # (b) Compute median Pelvis yaw and rotate whole clip cleanly to face +Y camera
    pel_yaws = []
    for k in range(n_inner0, n_inner1):
        R_pd = raw_world_rots["Pelvis"][k] @ pb_rest_world["Pelvis"].to_3x3().transposed()
        fp = R_pd @ Vector((0.0, 1.0, 0.0))
        pel_yaws.append(math.atan2(-fp.x, fp.y))
    med_yaw = sorted(pel_yaws)[len(pel_yaws) // 2] if pel_yaws else 0.0
    R_yaw_center = Matrix.Rotation(-med_yaw, 3, 'Z')
    for k in range(n_frames):
        rp = R_yaw_center @ Vector((root_pos[k].x, root_pos[k].y, 0.0))
        root_pos[k].x = rp.x
        root_pos[k].y = rp.y
        for b in bones_43:
            bn = b["name"]
            if bn == "Pivot":
                continue
            raw_world_rots[bn][k] = (R_yaw_center @ raw_world_rots[bn][k]).normalized()

    # (c) Calibrate permanent DWPose/Mixamo head-down pitch & yaw offset so median gaze looks straight at camera!
    hd_pitches, hd_yaws = [], []
    for k in range(n_inner0, n_inner1):
        R_hd_d = raw_world_rots["Head"][k] @ pb_rest_world["Head"].to_3x3().transposed()
        fh = (R_hd_d @ Vector((0.0, 1.0, 0.0))).normalized()
        hd_pitches.append(math.asin(clamp(fh.z, -1.0, 1.0)))
        hd_yaws.append(math.atan2(-fh.x, max(1e-4, fh.y)))
    med_hd_pitch = sorted(hd_pitches)[len(hd_pitches) // 2] if hd_pitches else 0.0
    med_hd_yaw = sorted(hd_yaws)[len(hd_yaws) // 2] if hd_yaws else 0.0
    # Target slight cute level gaze (+0.02 rad), remove full systematic downward tilt & sideways offset!
    corr_pitch = -med_hd_pitch + 0.02
    corr_yaw = -med_hd_yaw
    R_neck_fix = Matrix.Rotation(corr_yaw * 0.35, 3, 'Z') @ Matrix.Rotation(corr_pitch * 0.35, 3, 'X')
    R_head_fix = Matrix.Rotation(corr_yaw * 1.00, 3, 'Z') @ Matrix.Rotation(corr_pitch * 1.00, 3, 'X')
    for k in range(n_frames):
        raw_world_rots["Neck"][k] = (R_neck_fix @ raw_world_rots["Neck"][k]).normalized()
        raw_world_rots["Head"][k] = (R_head_fix @ raw_world_rots["Head"][k]).normalized()

    # (d) Clamp extreme frame-0/end forward hunch on Pelvis/Spine so clip starts & loops cleanly upright!
    for k in range(n_frames):
        R_pd = raw_world_rots["Pelvis"][k] @ pb_rest_world["Pelvis"].to_3x3().transposed()
        e_pel = R_pd.to_euler('ZXY')
        # In Blender Z-Up +Y fwd: euler.x < 0 is forward hunch (e.g. -26° at f0). Clamp to [-10°, +10°]!
        if abs(e_pel.x) > math.radians(10.0):
            clamped_x = clamp(e_pel.x, math.radians(-10.0), math.radians(10.0))
            dx_fix = clamped_x - e_pel.x
            R_hunch_fix = Matrix.Rotation(e_pel.z, 3, 'Z') @ Matrix.Rotation(dx_fix, 3, 'X') @ Matrix.Rotation(-e_pel.z, 3, 'Z')
            for bn in ("Pelvis", "Spine1", "Spine2", "Spine3", "Neck", "Head",
                       "L Clavicle", "L UpperArm", "L Forearm", "L Hand",
                       "L Thumb1", "L Thumb2", "L Thumb3", "L Index1", "L Index2", "L Index3", "L Middle1", "L Middle2", "L Middle3",
                       "R Clavicle", "R UpperArm", "R Forearm", "R Hand",
                       "R Thumb1", "R Thumb2", "R Thumb3", "R Index1", "R Index2", "R Index3", "R Middle1", "R Middle2", "R Middle3"):
                raw_world_rots[bn][k] = (R_hunch_fix @ raw_world_rots[bn][k]).normalized()

    # Smoothly ease entry (frames 0..16) and exit (frames n-17..n-1) Root XY back to (0, 0) for seamless in-game trigger!
    ease_n = min(18, n_frames // 10)
    for k in range(ease_n):
        a = smoothstep(k / float(max(1, ease_n - 1)))
        root_pos[k].x *= a
        root_pos[k].y *= a
    if not args.no_loop and n_frames > 2:
        for i in range(ease_n):
            k = n_frames - ease_n + i
            a = 1.0 - smoothstep(i / float(max(1, ease_n - 1)))
            root_pos[k].x *= a
            root_pos[k].y *= a

    # Soft radius limiter (smooth tanh knee, never clips abruptly)
    max_r = max(0.15, float(args.max_radius))
    for k in range(n_frames):
        r = math.hypot(root_pos[k].x, root_pos[k].y)
        if r > max_r * 0.85:
            r_new = max_r * 0.85 + (max_r * 0.15) * math.tanh((r - max_r * 0.85) / (max_r * 0.15))
            sc = r_new / max(1e-6, r)
            root_pos[k].x *= sc
            root_pos[k].y *= sc

    # Convert world rotations -> PB pose_bone basis quaternions (M_basis = M_rest_local^-1 @ (M_parent_w^-1 @ M_w))
    basis_quats: Dict[str, List[Quaternion]] = {b["name"]: [] for b in bones_43}
    for k in range(n_frames):
        for b in bones_43:
            bn = b["name"]
            pn = pb_parent[bn]
            R_w = raw_world_rots[bn][k]
            if pn is None:
                R_anim_loc = R_w
            else:
                R_anim_loc = raw_world_rots[pn][k].transposed() @ R_w
            R_basis = pb_rest_local[bn].to_3x3().transposed() @ R_anim_loc
            q = R_basis.to_quaternion().normalized()
            if k > 0 and basis_quats[bn][-1].dot(q) < 0.0:
                q.negate()
            basis_quats[bn].append(q)

    # Optional light temporal smoothing
    if args.smooth_passes > 0:
        for bn in basis_quats:
            if bn in ("IK", "Pivot"):
                continue
            basis_quats[bn] = smooth_quat_series(basis_quats[bn], passes=args.smooth_passes)

    # Clamp extreme noisy DWPose axial twist (around local +X bone axis) on UpperArm/Forearm to prevent candy-wrapper mesh pinch
    def clamp_axial_x_twist(q: Quaternion, max_deg: float) -> Quaternion:
        # Swing-twist around local X: q = q_swing @ q_twist_x
        qt = Quaternion((q.w, q.x, 0.0, 0.0))
        if qt.magnitude < 1e-6:
            return q.normalized()
        qt.normalize()
        ang = 2.0 * math.atan2(qt.x, qt.w)
        if ang > math.pi:
            ang -= 2.0 * math.pi
        elif ang < -math.pi:
            ang += 2.0 * math.pi
        max_rad = math.radians(max_deg)
        if abs(ang) <= max_rad:
            return q.normalized()
        q_swing = (q @ qt.inverted()).normalized()
        clamped_ang = clamp(ang, -max_rad, max_rad)
        qt_new = Quaternion((math.cos(clamped_ang * 0.5), math.sin(clamped_ang * 0.5), 0.0, 0.0))
        return (q_swing @ qt_new).normalized()

    for bn, max_tw in (("L UpperArm", 55.0), ("R UpperArm", 55.0), ("L Forearm", 55.0), ("R Forearm", 55.0), ("L Hand", 75.0), ("R Hand", 75.0)):
        prev_c = None
        for k in range(n_frames):
            qc = clamp_axial_x_twist(basis_quats[bn][k], max_tw)
            if prev_c is not None and prev_c.dot(qc) < 0.0:
                qc.negate()
            prev_c = qc.copy()
            basis_quats[bn][k] = qc

    # Loop seam cross-fade on final `loop_blend` frames so Frame 571 == Frame 1 seamlessly
    if not args.no_loop and args.loop_blend > 1 and n_frames > args.loop_blend + 2:
        lb = min(args.loop_blend, n_frames // 4)
        for i in range(lb):
            k = n_frames - lb + i
            alpha = smoothstep(i / float(lb - 1))
            root_pos[k] = root_pos[k].lerp(root_pos[0], alpha)
            for bn in basis_quats:
                q_end = basis_quats[bn][k]
                q_start = basis_quats[bn][0].copy()
                if q_end.dot(q_start) < 0.0:
                    q_start.negate()
                basis_quats[bn][k] = q_end.slerp(q_start, alpha).normalized()

    # Compute Root basis translations (Root location in pose_bone basis space!)
    R_root_rest_inv = pb_rest_local["Root"].to_3x3().transposed()
    t_root_rest = pb_rest_local["Root"].to_translation()

    def root_world_to_basis_loc(p_world: Vector) -> Vector:
        return R_root_rest_inv @ (p_world - t_root_rest)

    # 8. Helper to write Action curves using Blender 5.3.1 Channelbag API
    scene.render.fps = tgt_fps
    scene.render.fps_base = 1.0
    scene.frame_start = 1
    scene.frame_end = n_frames

    act = bpy.data.actions.new(name=args.action_name)
    act.use_fake_user = True
    act.use_frame_range = True
    act.frame_start = 1
    act.frame_end = n_frames
    if pb_arm.animation_data is None:
        pb_arm.animation_data_create()
    pb_arm.animation_data.action = act
    slot = pb_arm.animation_data.action_slot
    if slot is None:
        slot = act.slots.new(id_type='OBJECT', name=pb_arm.name)
        pb_arm.animation_data.action_slot = slot
    bag = anim_utils.action_ensure_channelbag_for_slot(act, slot)

    def write_all_curves(r_pos_list: List[Vector], q_map: Dict[str, List[Quaternion]]):
        # Clear existing fcurves cleanly
        for fc in list(bag.fcurves):
            bag.fcurves.remove(fc)

        for b in bones_43:
            bn = b["name"]
            pb = pb_arm.pose.bones[bn]
            rot_path = pb.path_from_id("rotation_quaternion")
            rot_fcs = [bag.fcurves.ensure(rot_path, index=i, group_name=bn) for i in range(4)]
            qs = q_map[bn]
            prev_q = None
            for k in range(n_frames):
                q = qs[k].normalized()
                if prev_q is not None and prev_q.dot(q) < 0.0:
                    q.negate()
                prev_q = q.copy()
                fnum = float(k + 1)
                for i in range(4):
                    kp = rot_fcs[i].keyframe_points.insert(fnum, float(q[i]), options={'FAST'})
                    kp.interpolation = 'LINEAR'
            for fc in rot_fcs:
                fc.update()

            if bn == "Root":
                loc_path = pb.path_from_id("location")
                loc_fcs = [bag.fcurves.ensure(loc_path, index=i, group_name=bn) for i in range(3)]
                for k in range(n_frames):
                    bl = root_world_to_basis_loc(r_pos_list[k])
                    fnum = float(k + 1)
                    for i in range(3):
                        kp = loc_fcs[i].keyframe_points.insert(fnum, float(bl[i]), options={'FAST'})
                        kp.interpolation = 'LINEAR'
                for fc in loc_fcs:
                    fc.update()

    write_all_curves(root_pos, basis_quats)

    # 9. Initial Ground Offset Calibration + Pre-Cleanup Foot Telemetry
    def sample_feet_all_frames() -> Tuple[Dict[str, List[Vector]], Dict[str, List[Vector]], Dict[str, List[Vector]], List[Matrix]]:
        toes = {"L": [], "R": []}
        ankles = {"L": [], "R": []}
        knees = {"L": [], "R": []}
        pel_mats = []
        for k in range(n_frames):
            scene.frame_set(k + 1)
            bpy.context.view_layer.update()
            pel_mats.append((pb_arm.matrix_world @ pb_arm.pose.bones["Pelvis"].matrix).copy())
            for side in ("L", "R"):
                toes[side].append(pb_arm.pose.bones[f"{side} Toe"].head.copy())
                ankles[side].append(pb_arm.pose.bones[f"{side} Foot"].head.copy())
                knees[side].append(pb_arm.pose.bones[f"{side} Calf"].head.copy())
        return toes, ankles, knees, pel_mats

    toes_pre, ankles_pre, knees_pre, pel_mats_pre = sample_feet_all_frames()
    # Ground-align vertical baseline using 5th percentile of lowest toe Z across the clip
    lowest_z_per_f = sorted(min(toes_pre["L"][k].z, toes_pre["R"][k].z) for k in range(n_frames))
    p05_z = lowest_z_per_f[max(0, int(0.05 * n_frames))]
    z_shift = 0.003 - p05_z
    for k in range(n_frames):
        root_pos[k].z += z_shift
    write_all_curves(root_pos, basis_quats)

    toes_pre, ankles_pre, knees_pre, pel_mats_pre = sample_feet_all_frames()

    def detect_planted_spans(toe_list: List[Vector], h_tol: float, v_tol: float, min_run: int = 4) -> List[Tuple[int, int, float, float]]:
        is_pl = [False] * n_frames
        for k in range(n_frames):
            if toe_list[k].z <= h_tol:
                if k == 0:
                    spd = math.hypot(toe_list[1].x - toe_list[0].x, toe_list[1].y - toe_list[0].y) if n_frames > 1 else 0.0
                else:
                    spd = math.hypot(toe_list[k].x - toe_list[k - 1].x, toe_list[k].y - toe_list[k - 1].y)
                if spd <= v_tol:
                    is_pl[k] = True
        spans = []
        k = 0
        while k < n_frames:
            if not is_pl[k]:
                k += 1
                continue
            j = k
            while j + 1 < n_frames and is_pl[j + 1]:
                j += 1
            if j - k + 1 >= min_run:
                xs = sorted(toe_list[m].x for m in range(k, j + 1))
                ys = sorted(toe_list[m].y for m in range(k, j + 1))
                ax, ay = xs[len(xs) // 2], ys[len(ys) // 2]
                spans.append((k, j, ax, ay))
            k = j + 1
        return spans

    def measure_max_slide_cm(toe_list: List[Vector], spans: List[Tuple[int, int, float, float]]) -> float:
        mx = 0.0
        for f0, f1, ax, ay in spans:
            for m in range(f0, f1 + 1):
                mx = max(mx, math.hypot(toe_list[m].x - ax, toe_list[m].y - ay) * 100.0)
        return mx

    spans_L = detect_planted_spans(toes_pre["L"], args.foot_height_tol, args.foot_vel_tol)
    spans_R = detect_planted_spans(toes_pre["R"], args.foot_height_tol, args.foot_vel_tol)
    pre_slide_L_cm = measure_max_slide_cm(toes_pre["L"], spans_L)
    pre_slide_R_cm = measure_max_slide_cm(toes_pre["R"], spans_R)

    # 10. Cleanup Pass 2: 2-Bone Leg IK Anti-Foot-Sliding Lock on Planted Spans!
    if not args.no_foot_lock:
        for side, spans in (("L", spans_L), ("R", spans_R)):
            if not spans:
                continue
            # Build per-frame blend weight & target toe XY for planted spans + 3-frame ease-in/out
            lock_w = [0.0] * n_frames
            lock_xy = [(toes_pre[side][k].x, toes_pre[side][k].y) for k in range(n_frames)]
            BLEND = 3
            for f0, f1, ax, ay in spans:
                for m in range(max(0, f0 - BLEND), min(n_frames, f1 + BLEND + 1)):
                    if m < f0:
                        w = smoothstep((m - (f0 - BLEND)) / float(BLEND))
                    elif m > f1:
                        w = smoothstep(((f1 + BLEND) - m) / float(BLEND))
                    else:
                        w = 1.0
                    if w > lock_w[m]:
                        lock_w[m] = w
                        lock_xy[m] = (ax, ay)

            foot_to_toe_loc = pb_rest_local[f"{side} Toe"].to_translation()
            for k in range(n_frames):
                w = lock_w[k]
                if w <= 1e-4:
                    continue
                scene.frame_set(k + 1)
                bpy.context.view_layer.update()
                W_pel = (pb_arm.matrix_world @ pb_arm.pose.bones["Pelvis"].matrix).copy()
                hip_pos = (W_pel @ pb_rest_local[f"{side} Thigh"]).to_translation()
                m_foot_cur = pb_arm.matrix_world @ pb_arm.pose.bones[f"{side} Foot"].matrix
                R_foot_w = m_foot_cur.to_3x3().copy()
                toe_cur = pb_arm.pose.bones[f"{side} Toe"].head.copy()
                knee_cur = pb_arm.pose.bones[f"{side} Calf"].head.copy()
                ankle_cur = pb_arm.pose.bones[f"{side} Foot"].head.copy()

                tx = toe_cur.x * (1.0 - w) + lock_xy[k][0] * w
                ty = toe_cur.y * (1.0 - w) + lock_xy[k][1] * w
                tz = max(0.0025, toe_cur.z * (1.0 - w) + 0.0025 * w)
                foot_to_toe_w = R_foot_w @ foot_to_toe_loc
                ankle_tgt = Vector((tx - foot_to_toe_w.x, ty - foot_to_toe_w.y, max(PB_REST_ANKLE_Z * 0.72, tz - foot_to_toe_w.z)))

                # Preserve natural mocap knee bend plane!
                mid_ha = (hip_pos + ankle_cur) * 0.5
                pole_v = knee_cur - mid_ha
                if pole_v.length < 1e-3:
                    pole_v = Vector((0.0, 1.0, 0.0))
                else:
                    pole_v.normalize()
                knee_pos, ankle_pos = solve_2bone_ik(hip_pos, ankle_tgt, PB_LEN_THIGH, PB_LEN_CALF, pole_v)

                W_leg = {"Pelvis": W_pel}
                W_leg[f"{side} Thigh"] = Matrix.Translation(hip_pos) @ basis_from_x_and_hint(knee_pos - hip_pos, pole_v, hint_is_y=True).to_4x4()
                W_leg[f"{side} Calf"]  = Matrix.Translation(knee_pos) @ basis_from_x_and_hint(ankle_pos - knee_pos, pole_v, hint_is_y=True).to_4x4()
                W_leg[f"{side} Foot"]  = Matrix.Translation(ankle_pos) @ R_foot_w.to_4x4()

                for bn in (f"{side} Thigh", f"{side} Calf", f"{side} Foot"):
                    pn = pb_parent[bn]
                    m_loc = W_leg[pn].inverted() @ W_leg[bn]
                    m_bas = pb_rest_local[bn].inverted() @ m_loc
                    basis_quats[bn][k] = m_bas.to_quaternion().normalized()

        write_all_curves(root_pos, basis_quats)

    # 11. Cleanup Pass 3: Strict Floor Safety Guard (MIN_TOE_Z >= 0.0002 m across ALL 571 frames!)
    floor_guard_iters = 0
    for _ in range(12):
        dips = []
        for k in range(n_frames):
            scene.frame_set(k + 1)
            bpy.context.view_layer.update()
            mz = min(pb_arm.pose.bones["L Toe"].head.z, pb_arm.pose.bones["R Toe"].head.z)
            if mz < 0.0005:
                dips.append((k, 0.0020 - mz))
        if not dips:
            break
        floor_guard_iters += 1
        # Apply smooth localized lift so there are no single-frame spikes
        lifts = [0.0] * n_frames
        for k, need in dips:
            for d in range(-2, 3):
                idx = k + d
                if 0 <= idx < n_frames:
                    w = 1.0 if d == 0 else (0.55 if abs(d) == 1 else 0.20)
                    lifts[idx] = max(lifts[idx], need * w)
        for k in range(n_frames):
            root_pos[k].z += lifts[k]
        # Keep exact loop equality on frame 1 & frame 571
        if not args.no_loop:
            z_seam = max(root_pos[0].z, root_pos[-1].z)
            root_pos[0].z = z_seam
            root_pos[-1].z = z_seam
        write_all_curves(root_pos, basis_quats)

    # 12. Full 571-Frame QA Telemetry & 10-Gesture Checkpoint Audit
    toes_post, _, _, _ = sample_feet_all_frames()
    min_toe_z = 999.0
    min_toe_f = -1
    min_toe_bone = ""
    below_zero = 0
    max_radius = 0.0
    for k in range(n_frames):
        scene.frame_set(k + 1); bpy.context.view_layer.update()
        rt = pb_arm.pose.bones["Root"].head
        max_radius = max(max_radius, math.hypot(rt.x, rt.y))
        for side in ("L", "R"):
            tz = toes_post[side][k].z
            if tz < min_toe_z:
                min_toe_z = tz; min_toe_f = k + 1; min_toe_bone = f"{side} Toe"
            if tz < 0.0:
                below_zero += 1

    post_slide_L_cm = measure_max_slide_cm(toes_post["L"], spans_L)
    post_slide_R_cm = measure_max_slide_cm(toes_post["R"], spans_R)

    # Root loop drift
    scene.frame_set(1); bpy.context.view_layer.update()
    r0 = pb_arm.pose.bones["Root"].head.copy()
    q0 = pb_arm.pose.bones["Root"].rotation_quaternion.copy()
    scene.frame_set(n_frames); bpy.context.view_layer.update()
    r1 = pb_arm.pose.bones["Root"].head.copy()
    q1 = pb_arm.pose.bones["Root"].rotation_quaternion.copy()

    # Finger motion activity check (proves DWPose finger animation actually transferred!)
    finger_max_deg = {}
    for bn in mapped_fingers:
        qs = basis_quats[bn]
        max_ang = max(math.degrees(qs[0].rotation_difference(q).angle) for q in qs) if qs else 0.0
        finger_max_deg[bn] = round(max_ang, 2)

    # 10 Cupid Dance gesture checkpoints
    GESTURE_CHECKS = [
        (5.0,  "Chest Heart"),
        (5.8,  "Diagonal Heart"),
        (6.4,  "Open Palms Pop"),
        (8.5,  "Self-Hug X"),
        (9.5,  "Cute Paws"),
        (11.5, "Sleep Cheek"),
        (13.5, "Blow Kiss"),
        (15.5, "Open Wave"),
        (17.0, "Cupid Shot"),
        (18.0, "Point Camera"),
    ]
    gesture_telemetry = []
    for sec, label in GESTURE_CHECKS:
        cf = clamp(int(round(sec * tgt_fps)) + 1, 1, n_frames)
        scene.frame_set(cf); bpy.context.view_layer.update()
        lh = pb_arm.pose.bones["L Hand"].head
        rh = pb_arm.pose.bones["R Hand"].head
        hd = pb_arm.pose.bones["Head"].head
        gesture_telemetry.append({
            "sec": sec, "frame": cf, "label": label,
            "hand_dist_cm": round((lh - rh).length * 100.0, 1),
            "lh_z_m": round(lh.z, 3), "rh_z_m": round(rh.z, 3),
            "rh_to_head_cm": round((rh - hd).length * 100.0, 1),
        })

    # Clean up source objects unless --keep-source
    if not args.keep_source:
        keep_objs = {pb_arm}
        for o in list(bpy.data.objects):
            if o not in keep_objs:
                bpy.data.objects.remove(o, do_unlink=True)
    else:
        src_arm.hide_viewport = True
        src_arm.hide_render = True

    # Build skinned preview mannequin + stage camera
    build_preview_mannequin(pb_arm, bones_43, pb_rest_world)
    build_stage_and_camera(scene)
    pb_arm.hide_render = True

    # Save isolated .blend + APF3-compatible JSON + QA JSON
    out_blend = os.path.join(args.out_dir, f"{args.prefix}_retargeted.blend")
    out_json  = os.path.join(args.out_dir, f"{args.action_name}_{args.prefix}.json")
    out_qa    = os.path.join(args.out_dir, f"{args.prefix}_qa.json")

    scene.frame_set(1); bpy.context.view_layer.update()
    bpy.ops.wm.save_as_mainfile(filepath=out_blend)

    sk_full, _ = pb_rig.load_skeleton(args.skeleton_json, use_43_only=False)
    pb_rig._export_action_to_json_bpy(
        bpy, Matrix, pb_arm, out_json, tgt_fps, 1, n_frames,
        args.action_name, f"chara/swat_male/emote/{args.action_name.lower()}.i3a", False, sk_full
    )

    qa = {
        "pipeline": "vid2anim_mocap_to_pb43_v1",
        "input_file": os.path.abspath(args.input),
        "input_format": src_format,
        "source_armature": src_arm.name if args.keep_source else "(cleaned)",
        "source_fps": round(src_fps, 3),
        "source_frame_range": [round(src_f0, 2), round(src_f1, 2)],
        "source_duration_sec": round(src_dur, 3),
        "facing_yaw_correction_deg": snapped_yaw_deg,
        "leg_scale_ratio": round(leg_scale, 4),
        "target_fps": tgt_fps,
        "target_frames": [1, n_frames],
        "target_duration_sec": round(actual_dur, 4),
        "pb_bones_total": len(bones_43),
        "mapped_pb_bones_count": len(pb_to_src),
        "mapped_fingers_count": len(mapped_fingers),
        "discarded_source_bones_count": len(discarded_src),
        "discarded_source_bones": discarded_src,
        "unmapped_pb_bones": unmapped_pb,
        "finger_max_motion_deg": finger_max_deg,
        "planted_spans_L": len(spans_L),
        "planted_spans_R": len(spans_R),
        "max_planted_slide_L_cm_before": round(pre_slide_L_cm, 2),
        "max_planted_slide_L_cm_after": round(post_slide_L_cm, 2),
        "max_planted_slide_R_cm_before": round(pre_slide_R_cm, 2),
        "max_planted_slide_R_cm_after": round(post_slide_R_cm, 2),
        "floor_guard_iters": floor_guard_iters,
        "min_toe_z_all_frames": round(min_toe_z, 5),
        "min_toe_frame": min_toe_f,
        "min_toe_bone": min_toe_bone,
        "below_zero_count": below_zero,
        "max_root_radius_m": round(max_radius, 3),
        "root_loop_drift_m": round((r1 - r0).length, 6),
        "root_yaw_drift_deg": round(math.degrees(q0.rotation_difference(q1).angle), 4),
        "gesture_checkpoints": gesture_telemetry,
        "outputs": {
            "blend": out_blend,
            "apf3_json": out_json,
            "qa_json": out_qa,
        },
        "elapsed_sec": round(time.perf_counter() - t_start, 2),
    }

    # Optional preview MP4 + 10-gesture stills
    if args.render_preview:
        out_mp4 = os.path.join(args.out_dir, f"{args.prefix}_preview_19s.mp4")
        stills_dir = os.path.join(args.out_dir, f"{args.prefix}_stills")
        os.makedirs(stills_dir, exist_ok=True)

        scene.render.engine = 'BLENDER_WORKBENCH'
        scene.display.shading.light = 'STUDIO'
        scene.display.shading.color_type = 'MATERIAL'
        scene.display.shading.show_shadows = True
        scene.display.shading.show_cavity = True
        scene.display.shading.cavity_type = 'BOTH'
        scene.render.resolution_x = 540
        scene.render.resolution_y = 676
        scene.render.resolution_percentage = 100
        scene.render.use_stamp = True
        scene.render.use_stamp_frame = True
        scene.render.use_stamp_time = True
        scene.render.use_stamp_note = True
        scene.render.stamp_note_text = f"PB Cupid Mocap Retarget ({args.prefix}) | 30 FPS | {actual_dur:.1f}s"
        for attr in ("use_stamp_date", "use_stamp_render_time", "use_stamp_camera", "use_stamp_scene",
                     "use_stamp_filename", "use_stamp_lens", "use_stamp_marker", "use_stamp_sequencer_strip"):
            setattr(scene.render, attr, False)
        scene.render.stamp_font_size = 14

        try:
            scene.render.image_settings.media_type = 'IMAGE'
        except Exception:
            pass
        scene.render.image_settings.file_format = 'PNG'
        for g in gesture_telemetry:
            scene.frame_set(g["frame"])
            scene.render.filepath = os.path.join(stills_dir, f"f{g['frame']:03d}.png")
            bpy.ops.render.render(write_still=True)

        try:
            scene.render.image_settings.media_type = 'VIDEO'
        except Exception:
            pass
        scene.render.image_settings.file_format = 'FFMPEG'
        scene.render.ffmpeg.format = 'MPEG4'
        scene.render.ffmpeg.codec = 'H264'
        scene.render.ffmpeg.constant_rate_factor = 'MEDIUM'
        scene.render.ffmpeg.ffmpeg_preset = 'GOOD'
        scene.render.filepath = out_mp4
        bpy.ops.render.render(animation=True)
        qa["outputs"]["preview_mp4"] = out_mp4
        qa["outputs"]["stills_dir"] = stills_dir

    with open(out_qa, "w", encoding="utf-8") as qf:
        json.dump(qa, qf, indent=2)

    print("=== MOCAP RETARGET TO PB43 COMPLETE ===")
    print(json.dumps(qa, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
