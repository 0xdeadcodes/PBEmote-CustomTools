#!/usr/bin/env python3
"""
upgrade_63track_pb.py — Upgrade a 43-track Point Blank Emote JSON to Full 63-Track Male & Female JSONs.
Runs cleanly inside Blender 4.x / 5.x (--background --factory-startup).

Key Improvements over 43-Track Exports:
  1. Activates 3 commonly static mocap tracks:
       - Spine2: Redistributes cumulative Spine1->Spine3 torso bend (30% / 35% / 35%) with exact
         0.0000 deg chain-rotation preservation (no drift on shoulders, arms, or head).
       - L/R Toe: Derives live toe dorsiflexion/roll around local +Z from live Foot pitch & floor contact
         without affecting MIN_TOE_Z floor clearance.
       - L/R Clavicle translation: Adds subtle anatomical scapular glide (~4-6 mm matching vanilla emotes)
         driven by arm elevation/protraction around each rig's native rest_t (active flags=0x03).
  2. Adds 8 forearm twist tracks (L/R Twist1-4):
       - Swing-twist decomposition of Forearm + Hand around local +X (20% on Twist1 collinear with Forearm,
         +25% per chained Twist2/Twist3/Twist4 segment up to 95% at wrist) to eliminate wrist candy-wrapper pinch.
  3. Adds 12 Ring & Little finger tracks (L/R Ring1-3, L/R Little1-3):
       - Optionally retargeted directly from a DWPose/Mixamo animated .glb (--glb), or safely inherited from
         the adjacent Middle finger curl if --glb is omitted.
  4. Retargets Female with Root Z scaling (--female-root-z-scale 1.0484) + 571-frame FK Floor Safety Guard
     guaranteeing MIN_TOE_Z >= 0.0020 m (0 frames below floor).

Usage:
  blender --background --factory-startup --python upgrade_63track_pb.py -- \
    --input-json "path/to/MyEmote_43.json" \
    --male-skeleton "path/to/SWAT_Male_skeleton.json" \
    --female-skeleton "path/to/SWAT_Female_skeleton.json" \
    --glb "path/to/mocap_dwpose.glb" \
    --out-dir "./out_63track" \
    --action-name "My_Emote"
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
from mathutils import Matrix, Quaternion, Vector
from bpy_extras import anim_utils


def parse_args(argv: List[str]) -> argparse.Namespace:
    if "--" in argv:
        argv = argv[argv.index("--") + 1 :]
    else:
        argv = []
    p = argparse.ArgumentParser(description="Upgrade 43-track PB emote JSON to full 63-track Male & Female JSONs")
    p.add_argument("--input-json", "-i", required=True, help="Input 43-track PB APF3 JSON (pb_emote_apf3_anim_v1)")
    p.add_argument("--male-skeleton", required=True, help="Path to SWAT_Male_skeleton.json (63 bones)")
    p.add_argument("--female-skeleton", default="", help="Optional path to SWAT_Female_skeleton.json (63 bones)")
    p.add_argument("--glb", default="", help="Optional animated DWPose/Mixamo .glb for Ring1-3 & Little1-3 fingers")
    p.add_argument("--out-dir", "-o", default=".", help="Output directory")
    p.add_argument("--action-name", default="", help="Override emote name (defaults to input JSON name)")
    p.add_argument("--fps", type=int, default=30, help="Target FPS (default 30)")
    p.add_argument("--female-root-z-scale", type=float, default=1.0484, help="Female Root Z multiplier (default 1.0484)")
    p.add_argument("--loop-blend", type=int, default=15, help="Loop seam blend frames at clip end (0 = disable)")
    return p.parse_args(argv)


def clamp(v: float, lo: float, hi: float) -> float:
    return max(lo, min(hi, v))


def smoothstep(t: float) -> float:
    t = clamp(t, 0.0, 1.0)
    return t * t * (3.0 - 2.0 * t)


def row16_to_mat(a: List[float]) -> Matrix:
    return Matrix((
        (a[0], a[4], a[8],  a[12]),
        (a[1], a[5], a[9],  a[13]),
        (a[2], a[6], a[10], a[14]),
        (a[3], a[7], a[11], a[15]),
    ))


def orthonormal_frame(primary: Vector, secondary: Vector) -> Matrix:
    x = primary.normalized() if primary.length > 1e-6 else Vector((1.0, 0.0, 0.0))
    y = secondary - x * secondary.dot(x)
    if y.length < 1e-5:
        fb = Vector((0.0, 1.0, 0.0)) if abs(x.y) < 0.9 else Vector((0.0, 0.0, 1.0))
        y = fb - x * fb.dot(x)
    y.normalize()
    z = x.cross(y).normalized()
    y = z.cross(x).normalized()
    return Matrix(((x.x, y.x, z.x), (x.y, y.y, z.y), (x.z, y.z, z.z)))


def smooth_floats(vals: List[float], passes: int = 2) -> List[float]:
    cur = list(vals)
    n = len(cur)
    if n < 3:
        return cur
    for _ in range(passes):
        nxt = [cur[0]]
        for i in range(1, n - 1):
            nxt.append(0.22 * cur[i - 1] + 0.56 * cur[i] + 0.22 * cur[i + 1])
        nxt.append(cur[-1])
        cur = nxt
    return cur


def smooth_quats(quats: List[Quaternion], passes: int = 1) -> List[Quaternion]:
    cur = [q.normalized() for q in quats]
    if len(cur) < 3:
        return cur
    for i in range(1, len(cur)):
        if cur[i - 1].dot(cur[i]) < 0.0:
            cur[i].negate()
    for _ in range(passes):
        nxt = [cur[0].copy()]
        for i in range(1, len(cur) - 1):
            q0, q1, q2 = cur[i - 1], cur[i], cur[i + 1]
            if q1.dot(q0) < 0.0:
                q0 = -q0
            if q1.dot(q2) < 0.0:
                q2 = -q2
            q = Quaternion((
                0.22 * q0.w + 0.56 * q1.w + 0.22 * q2.w,
                0.22 * q0.x + 0.56 * q1.x + 0.22 * q2.x,
                0.22 * q0.y + 0.56 * q1.y + 0.22 * q2.y,
                0.22 * q0.z + 0.56 * q1.z + 0.22 * q2.z,
            )).normalized()
            nxt.append(q)
        nxt.append(cur[-1].copy())
        cur = nxt
    return cur


def enforce_quat_continuity_and_loop(qs: List[Quaternion], loop_blend: int = 0) -> List[Quaternion]:
    out = [q.normalized() for q in qs]
    for k in range(1, len(out)):
        if out[k - 1].dot(out[k]) < 0.0:
            out[k].negate()
    if loop_blend > 1 and len(out) > loop_blend + 2:
        for i in range(loop_blend):
            k = len(out) - loop_blend + i
            a = smoothstep(i / float(loop_blend - 1))
            q0 = out[0].copy()
            if out[k].dot(q0) < 0.0:
                q0.negate()
            out[k] = out[k].slerp(q0, a).normalized()
        q_end = out[0].copy()
        if out[-2].dot(q_end) < 0.0:
            q_end.negate()
        out[-1] = q_end
    return out


def swing_twist_x(q: Quaternion) -> Tuple[Quaternion, Quaternion, float]:
    """Decompose unit quaternion q = q_swing * q_twist_x where q_twist_x is pure rotation around local +X."""
    qn = q.normalized()
    if qn.w < 0.0:
        qn = -qn
    qt = Quaternion((qn.w, qn.x, 0.0, 0.0))
    if qt.magnitude < 1e-7:
        qt = Quaternion((1.0, 0.0, 0.0, 0.0))
    else:
        qt.normalize()
    q_swing = (qn @ qt.inverted()).normalized()
    ang = 2.0 * math.atan2(qt.x, qt.w)
    if ang > math.pi:
        ang -= 2.0 * math.pi
    elif ang < -math.pi:
        ang += 2.0 * math.pi
    return q_swing, qt, ang


def load_skeleton_maps(path: str):
    sk = json.load(open(path, "r", encoding="utf-8"))
    bones = sk["bones"]
    by_idx = {b["index"]: b for b in bones}
    bone_order = [b["name"] for b in bones]
    parent_map = {b["name"]: (by_idx[b["parent"]]["name"] if b["parent"] >= 0 else None) for b in bones}
    rest_local = {b["name"]: row16_to_mat(b["local_matrix"]) for b in bones}
    rest_world = {b["name"]: row16_to_mat(b["world_matrix"]) for b in bones}
    return sk, bones, bone_order, parent_map, rest_local, rest_world


def extract_dwpose_ring_little_from_glb(
    glb_path: str,
    n_frames: int,
    loop_blend: int,
    pb_rest_world: Dict[str, Matrix],
    pb_rest_local: Dict[str, Matrix],
) -> Dict[str, List[Quaternion]]:
    bpy.ops.wm.read_factory_settings(use_empty=True)
    bpy.ops.import_scene.gltf(filepath=glb_path)
    arms = [o for o in bpy.data.objects if o.type == 'ARMATURE']
    if not arms:
        raise RuntimeError(f"No armature found in {glb_path}")
    src_arm = max(arms, key=lambda a: len(a.data.bones))

    act = src_arm.animation_data.action
    slot = src_arm.animation_data.action_slot
    if slot is None and act.slots:
        slot = act.slots[0]
        src_arm.animation_data.action_slot = slot
    bag = anim_utils.action_get_channelbag_for_slot(act, slot)
    xs = [kp.co.x for fc in bag.fcurves for kp in fc.keyframe_points]
    src_f0, src_f1 = min(xs), max(xs)
    scene = bpy.context.scene
    src_fps = float(scene.render.fps) / max(1e-6, float(scene.render.fps_base))
    src_dur = max(0.0, (src_f1 - src_f0) / max(1e-6, src_fps))

    src_bones = {b.name for b in src_arm.data.bones}
    def pick(cands: List[str]) -> str:
        for c in cands:
            if c in src_bones:
                return c
        raise KeyError(f"None of {cands} found in {glb_path}")

    src_map = {
        "L Hand":    pick(["mixamorig:LeftHand", "mixamorig_LeftHand", "LeftHand"]),
        "L Thumb1":  pick(["mixamorig:LeftHandThumb1", "mixamorig_LeftHandThumb1", "LeftHandThumb1"]),
        "L Middle1": pick(["mixamorig:LeftHandMiddle1", "mixamorig_LeftHandMiddle1", "LeftHandMiddle1"]),
        "L Ring1":   pick(["mixamorig:LeftHandRing1", "mixamorig_LeftHandRing1", "LeftHandRing1"]),
        "L Ring2":   pick(["mixamorig:LeftHandRing2", "mixamorig_LeftHandRing2", "LeftHandRing2"]),
        "L Ring3":   pick(["mixamorig:LeftHandRing3", "mixamorig_LeftHandRing3", "LeftHandRing3"]),
        "L Little1": pick(["mixamorig:LeftHandPinky1", "mixamorig_LeftHandPinky1", "LeftHandPinky1"]),
        "L Little2": pick(["mixamorig:LeftHandPinky2", "mixamorig_LeftHandPinky2", "LeftHandPinky2"]),
        "L Little3": pick(["mixamorig:LeftHandPinky3", "mixamorig_LeftHandPinky3", "LeftHandPinky3"]),
        "R Hand":    pick(["mixamorig:RightHand", "mixamorig_RightHand", "RightHand"]),
        "R Thumb1":  pick(["mixamorig:RightHandThumb1", "mixamorig_RightHandThumb1", "RightHandThumb1"]),
        "R Middle1": pick(["mixamorig:RightHandMiddle1", "mixamorig_RightHandMiddle1", "RightHandMiddle1"]),
        "R Ring1":   pick(["mixamorig:RightHandRing1", "mixamorig_RightHandRing1", "RightHandRing1"]),
        "R Ring2":   pick(["mixamorig:RightHandRing2", "mixamorig_RightHandRing2", "RightHandRing2"]),
        "R Ring3":   pick(["mixamorig:RightHandRing3", "mixamorig_RightHandRing3", "RightHandRing3"]),
        "R Little1": pick(["mixamorig:RightHandPinky1", "mixamorig_RightHandPinky1", "RightHandPinky1"]),
        "R Little2": pick(["mixamorig:RightHandPinky2", "mixamorig_RightHandPinky2", "RightHandPinky2"]),
        "R Little3": pick(["mixamorig:RightHandPinky3", "mixamorig_RightHandPinky3", "RightHandPinky3"]),
    }
    r_arm_name = pick(["mixamorig:RightArm", "mixamorig_RightArm", "RightArm"])
    l_arm_name = pick(["mixamorig:LeftArm", "mixamorig_LeftArm", "LeftArm"])

    child_aim = {
        "L Hand": "L Middle1", "R Hand": "R Middle1",
        "L Ring1": "L Ring2", "L Ring2": "L Ring3",
        "L Little1": "L Little2", "L Little2": "L Little3",
        "R Ring1": "R Ring2", "R Ring2": "R Ring3",
        "R Little1": "R Little2", "R Little2": "R Little3",
    }
    finger_parents = {
        "L Ring1": "L Hand", "L Ring2": "L Ring1", "L Ring3": "L Ring2",
        "L Little1": "L Hand", "L Little2": "L Little1", "L Little3": "L Little2",
        "R Ring1": "R Hand", "R Ring2": "R Ring1", "R Ring3": "R Ring2",
        "R Little1": "R Hand", "R Little2": "R Little1", "R Little3": "R Little2",
    }
    target_fingers = list(finger_parents.keys())

    src_mw = src_arm.matrix_world.copy()
    def s_rest_mat(sb: str) -> Matrix:
        return src_mw @ src_arm.data.bones[sb].matrix_local

    v_right = s_rest_mat(r_arm_name).to_translation() - s_rest_mat(l_arm_name).to_translation()
    v_right_xy = Vector((v_right.x, v_right.y, 0.0)).normalized()
    v_fwd = Vector((0.0, 0.0, 1.0)).cross(v_right_xy).normalized()
    snapped_yaw = round(math.degrees(math.atan2(v_fwd.x, v_fwd.y)) / 90.0) * 90.0
    R_align = Matrix.Rotation(math.radians(snapped_yaw), 3, 'Z')

    def s_pos(bn: str) -> Vector:
        return R_align @ s_rest_mat(src_map[bn]).to_translation()

    def s_rot(bn: str) -> Matrix:
        return (R_align @ s_rest_mat(src_map[bn]).to_3x3()).normalized()

    def get_frame(is_src: bool, bn: str) -> Matrix:
        def pos(n: str) -> Vector:
            return s_pos(n) if is_src else pb_rest_world[n].to_translation()
        p0 = pos(bn)
        side = bn[0]
        aim = (pos(child_aim[bn]) - p0).normalized() if bn in child_aim else (p0 - pos(bn[:-1] + "2")).normalized()
        sec = (pos(f"{side} Thumb1") - pos(f"{side} Middle1")).normalized()
        return orthonormal_frame(aim, sec)

    Q_align: Dict[str, Matrix] = {}
    R_src_rest: Dict[str, Matrix] = {}
    for bn in ["L Hand", "R Hand"] + target_fingers:
        R_src_rest[bn] = s_rot(bn)
        Q_align[bn] = get_frame(True, bn) @ get_frame(False, bn).transposed()

    world_rots: Dict[str, List[Matrix]] = {bn: [] for bn in ["L Hand", "R Hand"] + target_fingers}
    for k in range(n_frames):
        u = k / float(max(1, n_frames - 1))
        sf = clamp(src_f0 + u * src_dur * src_fps, src_f0, src_f1)
        fi = int(math.floor(sf))
        scene.frame_set(fi, subframe=sf - fi)
        bpy.context.view_layer.update()
        for bn in world_rots:
            sb = src_map[bn]
            R_sw = (R_align @ (src_arm.matrix_world @ src_arm.pose.bones[sb].matrix).to_3x3()).normalized()
            R_dw = R_sw @ R_src_rest[bn].transposed()
            world_rots[bn].append((R_dw @ Q_align[bn] @ pb_rest_world[bn].to_3x3()).normalized())

    local_quats: Dict[str, List[Quaternion]] = {}
    for bn in target_fingers:
        pn = finger_parents[bn]
        qs_bas = []
        R_loc_rest = pb_rest_local[bn].to_3x3()
        for k in range(n_frames):
            R_loc = world_rots[pn][k].transposed() @ world_rots[bn][k]
            q_bas = (R_loc_rest.transposed() @ R_loc).to_quaternion().normalized()
            eu = q_bas.to_euler('XYZ')
            eu.x = clamp(eu.x, math.radians(-20.0), math.radians(20.0))
            eu.y = clamp(eu.y, math.radians(-25.0), math.radians(25.0))
            eu.z = clamp(eu.z, math.radians(-35.0), math.radians(105.0))
            qs_bas.append(eu.to_quaternion().normalized())
        qs_bas = smooth_quats(qs_bas, passes=1)
        qs_bas = enforce_quat_continuity_and_loop(qs_bas, loop_blend=loop_blend)
        q_rest = R_loc_rest.to_quaternion().normalized()
        local_quats[bn] = enforce_quat_continuity_and_loop([(q_rest @ q).normalized() for q in qs_bas], loop_blend=0)

    return local_quats


def compute_fk_world(
    bone_order: List[str],
    parent_map: Dict[str, Optional[str]],
    rest_local: Dict[str, Matrix],
    tracks_t: Dict[str, Optional[List[Vector]]],
    tracks_r: Dict[str, List[Quaternion]],
    n_frames: int,
) -> List[Dict[str, Matrix]]:
    ordered = []
    seen = set()
    while len(ordered) < len(bone_order):
        for bn in bone_order:
            if bn in seen:
                continue
            pn = parent_map[bn]
            if pn is None or pn in seen:
                ordered.append(bn)
                seen.add(bn)

    frames_W: List[Dict[str, Matrix]] = []
    for k in range(n_frames):
        W: Dict[str, Matrix] = {}
        for bn in ordered:
            t_list = tracks_t.get(bn)
            tv = (t_list[0] if len(t_list) == 1 else t_list[k]) if (t_list and len(t_list) > 0) else rest_local[bn].to_translation()
            r_list = tracks_r[bn]
            qv = r_list[0] if len(r_list) == 1 else r_list[k]
            m_loc = Matrix.Translation(tv) @ qv.to_matrix().to_4x4()
            pn = parent_map[bn]
            W[bn] = m_loc if pn is None else (W[pn] @ m_loc)
        frames_W.append(W)
    return frames_W


def quat_span_deg(qs: List[Quaternion]) -> float:
    return 0.0 if len(qs) <= 1 else max(math.degrees(qs[0].rotation_difference(q).angle) for q in qs)


def vec_span_mm(vs: Optional[List[Vector]]) -> float:
    return 0.0 if (not vs or len(vs) <= 1) else max((v - vs[0]).length * 1000.0 for v in vs)


def build_rig_63_tracks(
    rig_label: str,
    skel_path: str,
    male_43_doc: dict,
    male_rest_local: Dict[str, Matrix],
    dwpose_ring_little: Optional[Dict[str, List[Quaternion]]],
    action_name: str,
    fps: int,
    n_frames: int,
    loop_blend: int,
    is_female: bool,
    female_root_z_scale: float,
):
    fixed_time = 1.0 / float(fps)
    duration = (n_frames - 1) * fixed_time
    _, _, bone_order, parent_map, rest_local, rest_world = load_skeleton_maps(skel_path)
    src_tracks = male_43_doc["tracks"]

    tracks_r: Dict[str, List[Quaternion]] = {}
    tracks_t: Dict[str, Optional[List[Vector]]] = {}

    for bn in bone_order:
        if bn in src_tracks:
            td = src_tracks[bn]
            rs_raw = td.get("rotations_xyzw") or []
            if len(rs_raw) == 0:
                q_r = rest_local[bn].to_quaternion().normalized()
                tracks_r[bn] = [q_r.copy() for _ in range(n_frames)]
            elif len(rs_raw) == 1:
                q0 = Quaternion((rs_raw[0][3], rs_raw[0][0], rs_raw[0][1], rs_raw[0][2])).normalized()
                tracks_r[bn] = [q0.copy() for _ in range(n_frames)]
            elif len(rs_raw) == n_frames:
                tracks_r[bn] = [Quaternion((r[3], r[0], r[1], r[2])).normalized() for r in rs_raw]
            else:
                # Resample variable-length tracks cleanly to n_frames
                qs_src = [Quaternion((r[3], r[0], r[1], r[2])).normalized() for r in rs_raw]
                resampled = []
                last_idx = len(qs_src) - 1
                for k in range(n_frames):
                    pos = (k / float(max(1, n_frames - 1))) * last_idx
                    i0 = int(math.floor(pos))
                    i1 = min(last_idx, i0 + 1)
                    frac = pos - i0
                    q0, q1 = qs_src[i0], qs_src[i1].copy()
                    if q0.dot(q1) < 0.0:
                        q1.negate()
                    resampled.append(q0.slerp(q1, frac).normalized())
                tracks_r[bn] = resampled

            ts_raw = td.get("translations")
            if bn == "Root" and ts_raw:
                scale_z = female_root_z_scale if is_female else 1.0
                if len(ts_raw) == 1:
                    v0 = Vector((ts_raw[0][0], ts_raw[0][1], ts_raw[0][2] * scale_z))
                    tracks_t[bn] = [v0.copy() for _ in range(n_frames)]
                elif len(ts_raw) == n_frames:
                    tracks_t[bn] = [Vector((v[0], v[1], v[2] * scale_z)) for v in ts_raw]
                else:
                    vs_src = [Vector((v[0], v[1], v[2] * scale_z)) for v in ts_raw]
                    last_idx = len(vs_src) - 1
                    res_t = []
                    for k in range(n_frames):
                        pos = (k / float(max(1, n_frames - 1))) * last_idx
                        i0 = int(math.floor(pos))
                        i1 = min(last_idx, i0 + 1)
                        res_t.append(vs_src[i0].lerp(vs_src[i1], pos - i0))
                    tracks_t[bn] = res_t
            else:
                tracks_t[bn] = None
        else:
            q_r = rest_local[bn].to_quaternion().normalized()
            tracks_r[bn] = [q_r.copy() for _ in range(n_frames)]
            tracks_t[bn] = None

    # 1. Activate Spine2 (30/35/35 distribution with exact Spine1*Spine2*Spine3 preservation)
    R_s1_r = male_rest_local["Spine1"].to_3x3()
    R_s2_r = male_rest_local["Spine2"].to_3x3()
    R_s3_r = male_rest_local["Spine3"].to_3x3()
    R_chain_rest = R_s1_r @ R_s2_r @ R_s3_r
    s1_new, s2_new, s3_new = [], [], []
    max_spine_err = 0.0
    for k in range(n_frames):
        R_chain = tracks_r["Spine1"][k].to_matrix() @ tracks_r["Spine2"][k].to_matrix() @ tracks_r["Spine3"][k].to_matrix()
        q_tot = (R_chain_rest.transposed() @ R_chain).to_quaternion().normalized()
        if q_tot.w < 0.0:
            q_tot.negate()
        q_id = Quaternion((1.0, 0.0, 0.0, 0.0))
        Rn1 = (R_s1_r @ q_id.slerp(q_tot, 0.30).to_matrix()).normalized()
        Rn2 = (R_s2_r @ q_id.slerp(q_tot, 0.35).to_matrix()).normalized()
        Rn3 = ((Rn1 @ Rn2).transposed() @ R_chain).normalized()
        max_spine_err = max(max_spine_err, math.degrees((Rn1 @ Rn2 @ Rn3).to_quaternion().rotation_difference(R_chain.to_quaternion()).angle))
        s1_new.append(Rn1.to_quaternion().normalized())
        s2_new.append(Rn2.to_quaternion().normalized())
        s3_new.append(Rn3.to_quaternion().normalized())

    tracks_r["Spine1"] = enforce_quat_continuity_and_loop(s1_new, loop_blend=0)
    tracks_r["Spine2"] = enforce_quat_continuity_and_loop(s2_new, loop_blend=0)
    tracks_r["Spine3"] = enforce_quat_continuity_and_loop(s3_new, loop_blend=0)

    # 2. Add L/R Twist1-4 from Forearm + Hand swing-twist decomposition
    twist_spans = {}
    for side in ("L", "R"):
        fa_bn, hd_bn = f"{side} Forearm", f"{side} Hand"
        q_fa_rest = male_rest_local[fa_bn].to_quaternion().normalized()
        q_hd_rest = male_rest_local[hd_bn].to_quaternion().normalized()
        raw_alphas, swings, prev_a = [], [], None
        for k in range(n_frames):
            q_sw, _, alpha_fa = swing_twist_x((q_fa_rest.inverted() @ tracks_r[fa_bn][k]).normalized())
            _, _, alpha_hd = swing_twist_x((tracks_r[hd_bn][k] @ q_hd_rest.inverted()).normalized())
            a_tot = alpha_fa + alpha_hd
            if prev_a is not None:
                while a_tot - prev_a > math.pi: a_tot -= 2.0 * math.pi
                while a_tot - prev_a < -math.pi: a_tot += 2.0 * math.pi
            prev_a = a_tot
            raw_alphas.append(clamp(a_tot, math.radians(-115.0), math.radians(115.0)))
            swings.append(q_sw)

        alphas = smooth_floats(raw_alphas, passes=1)
        if loop_blend > 1 and n_frames > loop_blend + 2:
            for i in range(loop_blend):
                k = n_frames - loop_blend + i
                w = smoothstep(i / float(loop_blend - 1))
                alphas[k] = alphas[k] * (1.0 - w) + alphas[0] * w
            alphas[-1] = alphas[0]
        twist_spans[side] = round(math.degrees(max(alphas) - min(alphas)), 2)

        tw1, tw2, tw3, tw4 = [], [], [], []
        for k in range(n_frames):
            a = alphas[k]
            tw1.append((q_fa_rest @ swings[k] @ Quaternion((math.cos(0.10 * a), math.sin(0.10 * a), 0.0, 0.0))).normalized())
            q_inc = Quaternion((math.cos(0.125 * a), math.sin(0.125 * a), 0.0, 0.0)).normalized()
            tw2.append(q_inc.copy()); tw3.append(q_inc.copy()); tw4.append(q_inc.copy())

        tracks_r[f"{side} Twist1"] = enforce_quat_continuity_and_loop(tw1)
        tracks_r[f"{side} Twist2"] = enforce_quat_continuity_and_loop(tw2)
        tracks_r[f"{side} Twist3"] = enforce_quat_continuity_and_loop(tw3)
        tracks_r[f"{side} Twist4"] = enforce_quat_continuity_and_loop(tw4)

    # 3. Add L/R Ring1-3 & Little1-3 (from DWPose GLB if provided, else soft inherit from Middle1-3)
    for side in ("L", "R"):
        for fname, scale_curl in (("Ring", 0.95), ("Little", 0.88)):
            for seg in ("1", "2", "3"):
                bn = f"{side} {fname}{seg}"
                if bn not in bone_order:
                    continue
                if dwpose_ring_little and bn in dwpose_ring_little:
                    tracks_r[bn] = enforce_quat_continuity_and_loop(dwpose_ring_little[bn])
                else:
                    mid_bn = f"{side} Middle{seg}"
                    q_bn_rest = male_rest_local[bn].to_quaternion().normalized()
                    q_mid_rest = male_rest_local[mid_bn].to_quaternion().normalized()
                    q_id = Quaternion((1.0, 0.0, 0.0, 0.0))
                    gen = []
                    for k in range(n_frames):
                        qd = (q_mid_rest.inverted() @ tracks_r[mid_bn][k]).normalized()
                        if qd.w < 0.0: qd.negate()
                        gen.append((q_bn_rest @ q_id.slerp(qd, scale_curl)).normalized())
                    tracks_r[bn] = enforce_quat_continuity_and_loop(gen)

    # 4. FK pass + Floor Guard + Active L/R Toe + Active L/R Clavicle translation
    frames_W_pre = compute_fk_world(bone_order, parent_map, rest_local, tracks_t, tracks_r, n_frames)
    raw_min_toe_z = min(min(frames_W_pre[k]["L Toe"].to_translation().z, frames_W_pre[k]["R Toe"].to_translation().z) for k in range(n_frames))
    floor_guard_z_offset = 0.0
    if raw_min_toe_z < 0.0020 and tracks_t.get("Root"):
        floor_guard_z_offset = 0.0020 - raw_min_toe_z
        for k in range(n_frames):
            tracks_t["Root"][k].z += floor_guard_z_offset
        frames_W_pre = compute_fk_world(bone_order, parent_map, rest_local, tracks_t, tracks_r, n_frames)

    # Active L/R Toe dorsiflexion
    for side in ("L", "R"):
        foot_bn, toe_bn = f"{side} Foot", f"{side} Toe"
        foot_fwd_loc = (rest_world[foot_bn].to_3x3().transposed() @ Vector((0.0, 1.0, 0.0))).normalized()
        q_toe_rest = male_rest_local[toe_bn].to_quaternion().normalized()
        raw_deg = []
        for k in range(n_frames):
            toe_z = frames_W_pre[k][toe_bn].to_translation().z
            fwd_w = (frames_W_pre[k][foot_bn].to_3x3() @ foot_fwd_loc).normalized()
            foot_pitch = math.degrees(math.asin(clamp(fwd_w.z, -1.0, 1.0)))
            w_gnd = smoothstep((0.065 - toe_z) / 0.050)
            raw_deg.append(clamp(-foot_pitch * 0.90, -10.0, 32.0) * w_gnd + clamp(foot_pitch * 0.25 - 3.5, -12.0, 8.0) * (1.0 - w_gnd))
        degs = smooth_floats(raw_deg, passes=2)
        if loop_blend > 1 and n_frames > loop_blend + 2:
            for i in range(loop_blend):
                k = n_frames - loop_blend + i
                w = smoothstep(i / float(loop_blend - 1))
                degs[k] = degs[k] * (1.0 - w) + degs[0] * w
            degs[-1] = degs[0]
        tracks_r[toe_bn] = enforce_quat_continuity_and_loop([
            (q_toe_rest @ Quaternion((math.cos(0.5 * math.radians(d)), 0.0, 0.0, math.sin(0.5 * math.radians(d))))).normalized()
            for d in degs
        ])

    # Active L/R Clavicle scapular translation (~4-6 mm around rig's native rest_t)
    for side in ("L", "R"):
        clav_bn, uarm_bn, farm_bn = f"{side} Clavicle", f"{side} UpperArm", f"{side} Forearm"
        rest_t_clav = rest_local[clav_bn].to_translation().copy()
        v_arm_rest = (rest_world["Neck"].to_3x3().transposed() @ (rest_world[farm_bn].to_translation() - rest_world[uarm_bn].to_translation())).normalized()
        s_z = 1.0 if side == "L" else -1.0
        dxs, dys, dzs = [], [], []
        for k in range(n_frames):
            W_nk = frames_W_pre[k]["Neck"]
            v_now = (W_nk.to_3x3().transposed() @ (frames_W_pre[k][farm_bn].to_translation() - frames_W_pre[k][uarm_bn].to_translation())).normalized()
            elev = clamp(v_now.x - v_arm_rest.x, -0.4, 1.3)
            prot = clamp(v_now.y - v_arm_rest.y, -0.6, 1.2)
            dxs.append(elev * 0.0048); dys.append(prot * 0.0040); dzs.append(-s_z * max(0.0, elev) * 0.0018)
        dxs, dys, dzs = smooth_floats(dxs, 2), smooth_floats(dys, 2), smooth_floats(dzs, 2)
        if loop_blend > 1 and n_frames > loop_blend + 2:
            for i in range(loop_blend):
                k = n_frames - loop_blend + i
                w = smoothstep(i / float(loop_blend - 1))
                dxs[k] = dxs[k] * (1.0 - w) + dxs[0] * w
                dys[k] = dys[k] * (1.0 - w) + dys[0] * w
                dzs[k] = dzs[k] * (1.0 - w) + dzs[0] * w
            dxs[-1], dys[-1], dzs[-1] = dxs[0], dys[0], dzs[0]
        tracks_t[clav_bn] = [Vector((rest_t_clav.x + dxs[k], rest_t_clav.y + dys[k], rest_t_clav.z + dzs[k])) for k in range(n_frames)]

    # 5. Final FK QA & Serialize
    frames_W = compute_fk_world(bone_order, parent_map, rest_local, tracks_t, tracks_r, n_frames)
    min_toe_z = min(min(frames_W[k]["L Toe"].to_translation().z, frames_W[k]["R Toe"].to_translation().z) for k in range(n_frames))
    below_zero = sum(1 for k in range(n_frames) if frames_W[k]["L Toe"].to_translation().z < 0.0 or frames_W[k]["R Toe"].to_translation().z < 0.0)
    r0, r1 = frames_W[0]["Root"].to_translation(), frames_W[-1]["Root"].to_translation()

    tracks_json = {}
    for bn in bone_order:
        r_qs, t_vs = tracks_r[bn], tracks_t[bn]
        is_cr = quat_span_deg(r_qs) < 0.02
        r_out = [[float(r_qs[0].x), float(r_qs[0].y), float(r_qs[0].z), float(r_qs[0].w)]] if is_cr else [[float(q.x), float(q.y), float(q.z), float(q.w)] for q in r_qs]
        inc_t = t_vs is not None
        is_ct = inc_t and (vec_span_mm(t_vs) < 0.05)
        t_out = None if not inc_t else ([[float(t_vs[0].x), float(t_vs[0].y), float(t_vs[0].z)]] if is_ct else [[float(v.x), float(v.y), float(v.z)] for v in t_vs])
        flags = 0x02 | (0x20 if is_cr else 0) | (0x01 if inc_t else 0) | (0x10 if is_ct else 0)
        tracks_json[bn] = {
            "flags": flags, "flags_hex": f"0x{flags:02X}", "key_count": n_frames,
            "fixed_time": fixed_time, "duration": duration,
            "const_t": is_ct, "const_r": is_cr, "const_s": False,
            "times": None, "translations": t_out, "rotations_xyzw": r_out, "scales": None,
        }

    rig_folder = "swat_female" if is_female else "swat_male"
    out_doc = {
        "format": "pb_emote_apf3_anim_v1",
        "path": f"chara/{rig_folder}/emote/{action_name.lower()}.i3a",
        "name": action_name, "entry_version": 1, "bone_count": len(bone_order),
        "bone_order": bone_order, "duration": duration, "fps_hint": float(fps),
        "coordinate_system": "Right-Handed Z-Up (+X Right, +Y Forward, +Z Up), quaternion xyzw, M_bl = M_i3^T",
        "tracks": tracks_json,
    }
    qa = {
        "rig": rig_label, "track_count": len(bone_order), "key_count": n_frames,
        "duration_sec": round(duration, 4), "min_toe_z_m": round(min_toe_z, 5),
        "below_zero_count": below_zero, "floor_guard_z_offset_m": round(floor_guard_z_offset, 5),
        "root_loop_drift_m": round((r1 - r0).length, 6),
        "spine_chain_err_deg": round(max_spine_err, 5),
        "twist_total_deg": twist_spans,
        "spine2_deg": round(quat_span_deg(tracks_r["Spine2"]), 2),
        "l_toe_deg": round(quat_span_deg(tracks_r["L Toe"]), 2),
        "r_toe_deg": round(quat_span_deg(tracks_r["R Toe"]), 2),
        "l_clavicle_t_mm": round(vec_span_mm(tracks_t["L Clavicle"]), 2),
        "r_clavicle_t_mm": round(vec_span_mm(tracks_t["R Clavicle"]), 2),
    }
    return out_doc, qa


def main() -> int:
    t0 = time.perf_counter()
    args = parse_args(sys.argv)
    os.makedirs(args.out_dir, exist_ok=True)

    male_43 = json.load(open(args.input_json, "r", encoding="utf-8"))
    action_name = args.action_name or male_43.get("name", "Custom_Emote")
    n_frames = max(int(t.get("key_count", 1)) for t in male_43["tracks"].values())
    if n_frames <= 1:
        dur_hint = float(male_43.get("duration", 1.0))
        n_frames = max(2, int(round(dur_hint * args.fps)) + 1)

    _, _, _, _, male_rest_local, male_rest_world = load_skeleton_maps(args.male_skeleton)

    dw_fingers = None
    if args.glb:
        dw_fingers = extract_dwpose_ring_little_from_glb(args.glb, n_frames, args.loop_blend, male_rest_world, male_rest_local)

    male_doc, male_qa = build_rig_63_tracks(
        "SWAT_Male (63 tracks)", args.male_skeleton, male_43, male_rest_local, dw_fingers,
        action_name, args.fps, n_frames, args.loop_blend, False, 1.0
    )
    out_male = os.path.join(args.out_dir, f"{action_name}_63_male.json")
    json.dump(male_doc, open(out_male, "w", encoding="utf-8"))

    report = {"elapsed_sec": 0.0, "male_json": out_male, "male_qa": male_qa}

    if args.female_skeleton:
        fem_doc, fem_qa = build_rig_63_tracks(
            "SWAT_Female (63 tracks)", args.female_skeleton, male_43, male_rest_local, dw_fingers,
            action_name, args.fps, n_frames, args.loop_blend, True, args.female_root_z_scale
        )
        out_fem = os.path.join(args.out_dir, f"{action_name}_63_female.json")
        json.dump(fem_doc, open(out_fem, "w", encoding="utf-8"))
        report["female_json"] = out_fem
        report["female_qa"] = fem_qa

    report["elapsed_sec"] = round(time.perf_counter() - t0, 2)
    out_qa = os.path.join(args.out_dir, f"{action_name}_63_qa.json")
    json.dump(report, open(out_qa, "w", encoding="utf-8"), indent=2)
    print(json.dumps(report, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
