"""Blender (Cycles) renderer for the independent vision validation set.

blender -b --factory-startup --python vision/blender/render_scenes.py -- <spec_dir> [--only NAME] [--samples N]

Reads <spec_dir>/scenes.json and <spec_dir>/tex/*.png (made by tensei_vision.sim.blender_spec make),
writes <spec_dir>/renders/*.jpg and renders/gt_export.json (piece top-face centres read back from the
Blender objects, converted to the board frame). Physically based: emissive screen under a glass/acrylic
sheet (Cycles refraction + Fresnel reflection), matte paper pieces, area lights, fisheye-polynomial lens.
"""
import json
import math
import sys
import time
from pathlib import Path

import bpy
import bmesh
from mathutils import Matrix, Vector

argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
SPEC_DIR = Path(argv[0])
ONLY = argv[argv.index("--only") + 1].split(",") if "--only" in argv else None
SAMPLES = int(argv[argv.index("--samples") + 1]) if "--samples" in argv else 64
SCALE = float(argv[argv.index("--scale") + 1]) if "--scale" in argv else 1.0
meta = json.loads((SPEC_DIR / "scenes.json").read_text())
TEX = SPEC_DIR / "tex"
OUT = SPEC_DIR / "renders"
OUT.mkdir(exist_ok=True)
BOARD_MM = meta["board_mm"]
PITCH = meta["pitch_mm"]
SCREEN_W_MM = meta["screen_px"][0] * PITCH
SCREEN_H_MM = meta["screen_px"][1] * PITCH

# radiometry (scene-linear, 'Standard' view transform): paper white ~0.7 at 500 lx
NITS = 0.7 / 135.0  # scene-linear units per cd/m^2
SCREEN_PEAK_NITS = 350.0
# area light power: E_top ~ 0.105 * P (two panels at 1.4 m / 1.6 m), paper radiance 0.85*E/pi -> 0.7 at P ~ 25 W
ENERGY_PER_500LX = float(argv[argv.index("--energy") + 1]) if "--energy" in argv else 25.0
GLARE_W = 35.0  # 1.2 x 0.3 m panel of ~6000 cd/m^2 seen in the sheet reflection


def w(p):
    """board mm (x, y, z into screen) -> Blender world metres."""
    return Vector((p[0] / 1000.0, -p[1] / 1000.0, -p[2] / 1000.0))


def reset():
    bpy.ops.wm.read_factory_settings(use_empty=True)
    sc = bpy.context.scene
    sc.render.engine = "CYCLES"
    prefs = bpy.context.preferences.addons["cycles"].preferences
    for dev_type in ("OPTIX", "CUDA"):
        try:
            prefs.compute_device_type = dev_type
            prefs.get_devices()
            if any(d.type == dev_type for d in prefs.devices):
                for d in prefs.devices:
                    d.use = d.type == dev_type
                sc.cycles.device = "GPU"
                break
        except Exception:
            continue
    sc.cycles.samples = SAMPLES
    sc.cycles.use_denoising = True
    sc.cycles.max_bounces = 6
    sc.cycles.transmission_bounces = 4
    sc.cycles.glossy_bounces = 3
    sc.cycles.diffuse_bounces = 2
    sc.cycles.caustics_reflective = False
    sc.cycles.caustics_refractive = False
    sc.cycles.blur_glossy = 1.0
    sc.render.resolution_x = int(3840 * SCALE)
    sc.render.resolution_y = int(2160 * SCALE)
    sc.render.resolution_percentage = 100
    sc.render.image_settings.file_format = "JPEG"
    sc.render.image_settings.quality = 95
    sc.view_settings.view_transform = "Standard"
    sc.view_settings.look = "None"
    sc.view_settings.exposure = 0.0
    sc.render.film_transparent = False
    world = bpy.data.worlds.new("room")
    world.use_nodes = True
    bg = world.node_tree.nodes["Background"]
    bg.inputs[0].default_value = (1, 1, 1, 1)
    bg.inputs[1].default_value = 0.04  # dim room fill
    sc.world = world
    return sc


def image(name, closest=False, srgb=True):
    img = bpy.data.images.load(str(TEX / name), check_existing=True)
    img.colorspace_settings.name = "sRGB" if srgb else "Non-Color"
    return img


def mat_texture(name, tex, emission=None, closest=False, roughness=0.85, cct_tint=(1, 1, 1)):
    m = bpy.data.materials.new(name)
    m.use_nodes = True
    nt = m.node_tree
    for n in list(nt.nodes):
        nt.nodes.remove(n)
    out = nt.nodes.new("ShaderNodeOutputMaterial")
    ti = nt.nodes.new("ShaderNodeTexImage")
    ti.image = image(tex)
    ti.interpolation = "Closest" if closest else "Linear"
    ti.extension = "EXTEND"
    if emission is not None:
        em = nt.nodes.new("ShaderNodeEmission")
        nt.links.new(ti.outputs["Color"], em.inputs["Color"])
        em.inputs["Strength"].default_value = emission
        nt.links.new(em.outputs[0], out.inputs["Surface"])
    else:
        bs = nt.nodes.new("ShaderNodeBsdfPrincipled")
        nt.links.new(ti.outputs["Color"], bs.inputs["Base Color"])
        bs.inputs["Roughness"].default_value = roughness
        for key in ("Specular IOR Level", "Specular"):
            if key in bs.inputs:
                bs.inputs[key].default_value = 0.15  # matte print
        nt.links.new(bs.outputs[0], out.inputs["Surface"])
    return m


def mat_simple(name, color, roughness=0.6):
    m = bpy.data.materials.new(name)
    m.use_nodes = True
    bs = m.node_tree.nodes["Principled BSDF"]
    bs.inputs["Base Color"].default_value = (*color, 1)
    bs.inputs["Roughness"].default_value = roughness
    return m


def mat_glass(thickness_mm):
    m = bpy.data.materials.new("cover_sheet")
    m.use_nodes = True
    nt = m.node_tree
    for n in list(nt.nodes):
        nt.nodes.remove(n)
    out = nt.nodes.new("ShaderNodeOutputMaterial")
    g = nt.nodes.new("ShaderNodeBsdfGlass")
    g.inputs["IOR"].default_value = 1.5
    g.inputs["Roughness"].default_value = 0.02  # light anti-glare
    nt.links.new(g.outputs[0], out.inputs["Surface"])
    return m


def add_box(spec, mats_cache):
    """Generic textured box in the board frame: faces {"ax,sg": [tex, u_axis, u_sign, v_axis, v_sign]}."""
    c = spec["centre"]
    A = spec["axes"]
    h = spec["half"]
    me = bpy.data.meshes.new(spec["tag"])
    bm = bmesh.new()
    uv = bm.loops.layers.uv.new("UVMap")
    mats = []
    for ax in range(3):
        for sg in (-1, 1):
            key = f"{ax},{sg}"
            others = [i for i in range(3) if i != ax]
            face_def = spec["faces"].get(key)
            # 4 corners of the face (local coords), ordered counter-clockwise seen from outside
            a, b = others
            corners_loc = []
            for (sa, sb) in ((-1, -1), (1, -1), (1, 1), (-1, 1)):
                p = [0.0, 0.0, 0.0]
                p[ax] = sg * h[ax]
                p[a] = sa * h[a]
                p[b] = sb * h[b]
                corners_loc.append(p)
            verts = []
            for p in corners_loc:
                pb = [c[i] + sum(p[k] * A[k][i] for k in range(3)) for i in range(3)]
                verts.append(bm.verts.new(w(pb)))
            try:
                f = bm.faces.new(verts)
            except ValueError:
                continue
            # outward normal check (flip if needed)
            nb = [sg * A[ax][i] for i in range(3)]
            nw = Vector((nb[0], -nb[1], -nb[2]))
            bm.normal_update()
            if f.normal.dot(nw) < 0:
                f.normal_flip()
            if face_def is not None:
                tex, ua, us, va, vs = face_def
                if tex not in mats_cache:
                    mats_cache[tex] = mat_texture(tex, tex)
                mat = mats_cache[tex]
            else:
                if "_grey" not in mats_cache:
                    mats_cache["_grey"] = mat_simple("piece_bottom", (0.5, 0.5, 0.5), 0.8)
                mat = mats_cache["_grey"]
            if mat.name not in [m.name for m in mats]:
                mats.append(mat)
            f.material_index = [m.name for m in mats].index(mat.name)
            for loop in f.loops:
                # recover local coords of this vertex
                pw = loop.vert.co
                pb = Vector((pw.x * 1000 - c[0], -pw.y * 1000 - c[1], -pw.z * 1000 - c[2]))
                loc = [sum(pb[i] * A[k][i] for i in range(3)) for k in range(3)]
                if face_def is not None:
                    tex, ua, us, va, vs = face_def
                    u = (us * loc[ua] / h[ua] + 1) / 2
                    vt = (vs * loc[va] / h[va] + 1) / 2
                    loop[uv].uv = (u, 1 - vt)
    bm.to_mesh(me)
    bm.free()
    ob = bpy.data.objects.new(spec["tag"], me)
    for m in mats:
        me.materials.append(m)
    bpy.context.scene.collection.objects.link(ob)
    return ob


def add_screen(tex_name, sheet_t):
    me = bpy.data.meshes.new("screen")
    bm = bmesh.new()
    uv = bm.loops.layers.uv.new("UVMap")
    pts = [(0, SCREEN_H_MM), (SCREEN_W_MM, SCREEN_H_MM), (SCREEN_W_MM, 0), (0, 0)]
    vs = [bm.verts.new(w((x, y, 0.0))) for x, y in pts]
    f = bm.faces.new(vs)
    bm.normal_update()
    if f.normal.z < 0:
        f.normal_flip()
    for loop in f.loops:
        x = loop.vert.co.x * 1000
        y = -loop.vert.co.y * 1000
        loop[uv].uv = (x / SCREEN_W_MM, 1 - y / SCREEN_H_MM)
    bm.to_mesh(me)
    bm.free()
    ob = bpy.data.objects.new("screen", me)
    ob.data.materials.append(mat_texture("screen_mat", tex_name, emission=SCREEN_PEAK_NITS * NITS, closest=True))
    bpy.context.scene.collection.objects.link(ob)
    # cabinet top around the screen (matte dark)
    bpy.ops.mesh.primitive_plane_add(size=1, location=(SCREEN_W_MM / 2000, -SCREEN_H_MM / 2000, -0.0005))
    cab = bpy.context.object
    cab.scale = ((SCREEN_W_MM + 200) / 1000, (SCREEN_H_MM + 200) / 1000, 1)
    cab.data.materials.append(mat_simple("cabinet", (0.06, 0.06, 0.06), 0.7))
    # cover sheet (glass/acrylic), covering the whole screen
    if sheet_t > 0:
        bpy.ops.mesh.primitive_cube_add(size=1, location=(SCREEN_W_MM / 2000, -SCREEN_H_MM / 2000, sheet_t / 2000 + 0.00001))
        g = bpy.context.object
        g.scale = ((SCREEN_W_MM + 20) / 1000, (SCREEN_H_MM + 20) / 1000, sheet_t / 1000)
        g.data.materials.append(mat_glass(sheet_t))


def add_lights(lux, cct, glare):
    # two diffuse ceiling panels placed so their reflections in the cover sheet stay out of view
    tint = cct_rgb(cct)
    E_target = lux  # lux on the piece tops
    # an area light of power P (W) and area A at distance d, angle a: E ~ (P/(pi*A)) * A * cos^2/d^2 ... calibrated empirically
    for side in (-1, 1):
        bpy.ops.object.light_add(type="AREA", location=(SCREEN_W_MM / 2000 - 0.24 + side * 1.4, -BOARD_MM / 2000, 1.6))
        L = bpy.context.object
        L.data.shape = "RECTANGLE"
        L.data.size = 0.6
        L.data.size_y = 2.0
        L.data.color = tint
        L.data.energy = ENERGY_PER_500LX * E_target / 500.0
        L.rotation_euler = (0, math.radians(-side * 42), 0)
    if glare:
        bpy.ops.object.light_add(type="AREA", location=(BOARD_MM / 2000 + 0.05, -BOARD_MM / 2000 - 0.35, 1.5))
        L = bpy.context.object
        L.data.shape = "RECTANGLE"
        L.data.size = 1.2
        L.data.size_y = 0.3
        L.data.color = tint
        L.data.energy = GLARE_W


def cct_rgb(cct):
    table = {2700: (1.0, 0.70, 0.42), 3000: (1.0, 0.74, 0.50), 4000: (1.0, 0.86, 0.72), 5000: (1.0, 0.94, 0.88), 6500: (1.0, 1.0, 1.0)}
    ks = sorted(table)
    c = min(max(cct, ks[0]), ks[-1])
    for a, b in zip(ks, ks[1:]):
        if a <= c <= b:
            t = (c - a) / (b - a)
            return tuple((1 - t) * table[a][i] + t * table[b][i] for i in range(3))
    return (1, 1, 1)


def add_camera(lens, pos_mm, R):
    cam = bpy.data.cameras.new("cam")
    L = meta["lenses"][lens]
    cam.sensor_fit = "HORIZONTAL"
    cam.sensor_width = L["sensor_mm"][0]
    cam.sensor_height = L["sensor_mm"][1]
    cam.clip_start = 0.01
    try:
        cam.type = "PANO"
        cam.panorama_type = "FISHEYE_LENS_POLYNOMIAL"
        # Cycles: theta = -(k0 + k1 r + k2 r^2 + k3 r^3 + k4 r^4)  (r in mm on the sensor)
        cam.fisheye_polynomial_k0 = 0.0
        cam.fisheye_polynomial_k1 = -L["k1"]
        cam.fisheye_polynomial_k2 = 0.0
        cam.fisheye_polynomial_k3 = -L["k3"]
        cam.fisheye_polynomial_k4 = 0.0
    except Exception as e:  # pragma: no cover
        print("fisheye polynomial unavailable, using pinhole", e)
        cam.type = "PERSP"
        cam.lens = L["f_mm"]
    ob = bpy.data.objects.new("cam", cam)
    bpy.context.scene.collection.objects.link(ob)
    M = Matrix([R[0], R[1], R[2]]).to_4x4()
    M.translation = w(pos_mm)
    ob.matrix_world = M
    bpy.context.scene.camera = ob
    return ob


def add_arm(a):
    p0, p1 = w(a["p0"]), w(a["p1"])
    d = p1 - p0
    L = d.length
    bpy.ops.mesh.primitive_cylinder_add(radius=a["r"] / 1000, depth=L, location=(p0 + p1) / 2)
    cyl = bpy.context.object
    cyl.rotation_mode = "QUATERNION"
    cyl.rotation_quaternion = Vector((0, 0, 1)).rotation_difference(d.normalized())
    cyl.data.materials.append(mat_simple("skin", (0.62, 0.42, 0.33), 0.5))
    bpy.ops.mesh.primitive_uv_sphere_add(radius=a["r"] * 1.2 / 1000, location=p1)
    bpy.context.object.data.materials.append(mat_simple("skin2", (0.62, 0.42, 0.33), 0.5))


def top_centre_board(ob, spec):
    """Centre of the box's +axis2 face read back from the Blender object -> board frame (x, y)."""
    me = ob.data
    best = None
    for poly in me.polygons:
        cw = ob.matrix_world @ poly.center
        nb = ob.matrix_world.to_3x3() @ poly.normal
        if best is None or nb.z > best[0]:
            best = (nb.z, cw)
    cw = best[1]
    return cw.x * 1000, -cw.y * 1000, -cw.z * 1000


gt_path = OUT / "gt_export.json"
gt_export = json.loads(gt_path.read_text()) if gt_path.exists() else {}
t_all = time.time()
for spec in meta["specs"]:
    if ONLY and spec["name"] not in ONLY:
        continue
    for k, fr in enumerate(spec["frames"]):
        target = OUT / fr["file"]
        if target.exists():
            continue
        t0 = time.time()
        sc = reset()
        scr = spec["screen"]
        if spec.get("screen_first_only") and k > 0:
            scr = spec["screen_rest"]
        add_screen(scr, spec["sheet_t"])
        add_lights(spec["lux"], spec["cct"], spec["glare"])
        cache = {}
        objs = [(add_box(b, cache), b) for b in fr["boxes"]]
        for a in fr["arms"]:
            add_arm(a)
        add_camera(spec["lens"], fr["cam_pos_mm"], fr["cam_R"])
        sc.cycles.seed = k * 7 + 1
        sc.render.filepath = str(target)
        bpy.ops.render.render(write_still=True)
        if spec["kind"] == "scan" and k == 0:
            g = {}
            for ob, b in objs:
                if b["tag"].startswith("piece_"):
                    x, y, z = top_centre_board(ob, b)
                    g[b["tag"].split("_")[1]] = {"x": x, "y": y, "z_top": z}
            gt_export[spec["name"]] = g
            gt_path.write_text(json.dumps(gt_export, indent=1))
        print(f"RENDERED {fr['file']} in {time.time() - t0:.1f}s", flush=True)
print(f"ALL DONE in {time.time() - t_all:.0f}s", flush=True)
