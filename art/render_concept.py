# Concept render of the Shard with belly jump boosters. Run: blender -b -P render_concept.py -- <art dir> <out dir>
import bpy, bmesh, math, sys, os
from mathutils import Vector, Matrix, Euler

argv = sys.argv[sys.argv.index('--') + 1:]
ART, OUT = argv[0], argv[1]
os.makedirs(OUT, exist_ok=True)

bpy.ops.wm.read_factory_settings(use_empty=True)
scene = bpy.context.scene

# ---------- hull ----------
bpy.ops.wm.obj_import(filepath=os.path.join(ART, 'shard.obj'), forward_axis='Y', up_axis='Z')
hull_parts = [o for o in bpy.context.selected_objects]
img = bpy.data.images.load(os.path.join(ART, 'src', 'corvette1_b.png'))
hull_mat = bpy.data.materials.new('Hull')
nt = hull_mat.node_tree
bsdf = nt.nodes['Principled BSDF']
tex = nt.nodes.new('ShaderNodeTexImage'); tex.image = img
nt.links.new(tex.outputs['Color'], bsdf.inputs['Base Color'])
bsdf.inputs['Roughness'].default_value = 0.55
bsdf.inputs['Metallic'].default_value = 0.2
for o in hull_parts:
    o.data.materials.clear(); o.data.materials.append(hull_mat)
    for p in o.data.polygons: p.use_smooth = False

def mat_simple(name, color, rough=0.4, metal=0.8):
    m = bpy.data.materials.new(name)
    b = m.node_tree.nodes['Principled BSDF']
    b.inputs['Base Color'].default_value = (*color, 1)
    b.inputs['Roughness'].default_value = rough
    b.inputs['Metallic'].default_value = metal
    return m

fairing_mat = mat_simple('Fairing', (0.085, 0.09, 0.095), 0.7, 0.2)
nozzle_mat = mat_simple('Nozzle', (0.12, 0.09, 0.07), 0.75, 0.0)
throat_dark = mat_simple('ThroatDark', (0.02, 0.018, 0.016), 0.8, 0.3)
ring_mat = mat_simple('Rings', (0.04, 0.035, 0.03), 0.5, 0.6)
throat_mat = bpy.data.materials.new('Throat')
tn = throat_mat.node_tree; tb = tn.nodes['Principled BSDF']
tb.inputs['Base Color'].default_value = (1, 0.5, 0.15, 1)
tb.inputs['Emission Color'].default_value = (1, 0.55, 0.2, 1)
tb.inputs['Emission Strength'].default_value = 30

def plume_mat(name, color, strength, alpha):
    m = bpy.data.materials.new(name)
    t = m.node_tree; t.nodes.clear()
    out = t.nodes.new('ShaderNodeOutputMaterial')
    em = t.nodes.new('ShaderNodeEmission'); em.inputs['Color'].default_value = (*color, 1); em.inputs['Strength'].default_value = strength
    tr = t.nodes.new('ShaderNodeBsdfTransparent')
    mix = t.nodes.new('ShaderNodeMixShader')
    # fade along the plume: generated z runs 0 at the nozzle to 1 at the tip
    tc = t.nodes.new('ShaderNodeTexCoord')
    sep = t.nodes.new('ShaderNodeSeparateXYZ')
    ramp = t.nodes.new('ShaderNodeValToRGB')
    ramp.color_ramp.elements[0].position = 0.0; ramp.color_ramp.elements[0].color = (alpha, alpha, alpha, 1)
    ramp.color_ramp.elements[1].position = 1.0; ramp.color_ramp.elements[1].color = (0, 0, 0, 1)
    t.links.new(tc.outputs['Generated'], sep.inputs[0])
    t.links.new(sep.outputs['Z'], ramp.inputs['Fac'])
    t.links.new(ramp.outputs['Color'], mix.inputs['Fac'])
    t.links.new(tr.outputs[0], mix.inputs[1]); t.links.new(em.outputs[0], mix.inputs[2])
    t.links.new(mix.outputs[0], out.inputs['Surface'])
    m.surface_render_method = 'BLENDED'
    return m

core_mat = plume_mat('PlumeCore', (1.0, 0.75, 0.35), 9, 1.0)
flame_mat = plume_mat('PlumeFlame', (1.0, 0.3, 0.04), 4, 0.7)
smoke_mat = bpy.data.materials.new('Smoke')
sn = smoke_mat.node_tree; sn.nodes.clear()
so = sn.nodes.new('ShaderNodeOutputMaterial'); sv = sn.nodes.new('ShaderNodeVolumePrincipled')
sv.inputs['Color'].default_value = (0.75, 0.74, 0.72, 1); sv.inputs['Density'].default_value = 0.15
sn.links.new(sv.outputs[0], so.inputs['Volume'])

def link(o, coll=None):
    (coll or scene.collection).objects.link(o)

def obj_from_op(op, **kw):
    op(**kw); return bpy.context.active_object

PLUME_TAG = 'fx_'
NOZZLES = []   # (exit point, exhaust dir, exit radius, plume length, group)

def hull_point(target, d):
    """where a ray coming back along the exhaust direction meets the hull"""
    dg = bpy.context.evaluated_depsgraph_get()
    hit, loc, nrm, idx, ob, mtx = scene.ray_cast(dg, Vector(target) + Vector(d) * 12, -Vector(d))
    return (loc, nrm) if hit else (Vector(target), Vector(d))

def trim_to_hull(ob, p, hn, d, r):
    """clip a mesh to the hull's local surface planes around the opening (the keel is convex there)"""
    planes = [(p, hn)]
    ax = d.orthogonal().normalized(); ay = d.cross(ax).normalized()
    dg = bpy.context.evaluated_depsgraph_get()
    for k in range(8):
        a = k * math.pi / 4
        off = (ax * math.cos(a) + ay * math.sin(a)) * (r * 1.4)
        hit, loc, nrm, *_ = scene.ray_cast(dg, p + off + d * 12, -d)
        if hit and not ob.name.startswith('Cyl') or hit:
            planes.append((loc, nrm))
    bpy.context.view_layer.update()
    inv = ob.matrix_world.inverted()
    bm = bmesh.new(); bm.from_mesh(ob.data)
    for co, no in planes:
        if no.dot(d) < 0.2: continue
        bmesh.ops.bisect_plane(bm, geom=bm.verts[:] + bm.edges[:] + bm.faces[:], plane_co=inv @ (co - no * 0.01),
                               plane_no=(inv.to_3x3() @ no).normalized(), clear_outer=True)
    bm.to_mesh(ob.data); bm.free()

# flush nozzle: the bell sits inside the hull and its exit is cut into the plating, so you look straight into it
def recessed_nozzle(target, d, depth, exit_r, throat_r, plume_len, group):
    d = Vector(d).normalized(); rot = d.to_track_quat('Z', 'Y').to_euler()
    p, hn = hull_point(target, d)
    # the bell's exit sits recessed inside the plating; the opening is where the bore meets the hull
    rec = exit_r * 0.8
    e = p - d * rec
    L0 = depth + 0.6; L1 = rec + 6
    cut = obj_from_op(bpy.ops.mesh.primitive_cylinder_add, vertices=48, radius=exit_r + 0.05, depth=L0 + L1, location=e + d * ((L1 - L0) / 2))
    cut.rotation_euler = rot
    for h in hull_parts:
        m = h.modifiers.new('cut', 'BOOLEAN'); m.object = cut; m.operation = 'DIFFERENCE'; m.solver = 'EXACT'
        bpy.context.view_layer.objects.active = h
        try:
            bpy.ops.object.modifier_apply(modifier=m.name)
        except Exception as ex:
            print('boolean failed on', h.name, ex); h.modifiers.remove(m)
    bpy.data.objects.remove(cut, do_unlink=True)
    # bore wall from the bell exit out to the plating, so the opening has depth
    bore = obj_from_op(bpy.ops.mesh.primitive_cylinder_add, vertices=48, radius=exit_r, depth=rec * 2, end_fill_type='NOTHING', location=e + d * rec)
    bore.rotation_euler = rot; bore.data.materials.append(fairing_mat)
    trim_to_hull(bore, p, hn, d, exit_r)
    bell = obj_from_op(bpy.ops.mesh.primitive_cone_add, vertices=48, radius1=throat_r, radius2=exit_r, depth=depth,
                       end_fill_type='NOTHING', location=e - d * (depth / 2))
    bell.rotation_euler = rot; bell.data.materials.append(nozzle_mat)
    sol = bell.modifiers.new('thick', 'SOLIDIFY'); sol.thickness = 0.1
    trim_to_hull(bell, p, hn, d, exit_r)
    cap = obj_from_op(bpy.ops.mesh.primitive_circle_add, vertices=48, radius=throat_r * 1.02, fill_type='NGON', location=e - d * (depth + 0.02))
    cap.rotation_euler = rot; cap.data.materials.append(throat_dark)
    for k in range(1, 5):
        f = k / 5
        ring = obj_from_op(bpy.ops.mesh.primitive_torus_add, major_radius=throat_r + (exit_r - throat_r) * f - 0.03, minor_radius=0.035,
                           location=e - d * (depth * (1 - f)))
        ring.rotation_euler = rot; ring.data.materials.append(ring_mat)
    p = e
    NOZZLES.append((p, d, exit_r, throat_r, depth, plume_len, group))

def plumes(state):
    for p, d, exit_r, throat_r, depth, plume_len, group in NOZZLES:
        lit = group == 'sus' and state != 'off' or (state == 'boost' and group in ('aft', 'rstab')) or (state == 'retro' and group in ('fwd', 'fstab'))
        if not lit: continue
        rot = d.to_track_quat('Z', 'Y').to_euler()
        glow = obj_from_op(bpy.ops.mesh.primitive_circle_add, vertices=48, radius=throat_r * 1.05, fill_type='NGON', location=p - d * (depth - 0.05))
        glow.rotation_euler = rot; glow.data.materials.append(throat_mat); glow.name = PLUME_TAG + 'glow'
        for L, r1, m in ((plume_len * 0.35, exit_r * 0.7, core_mat), (plume_len, exit_r * 1.3, flame_mat)):
            c = obj_from_op(bpy.ops.mesh.primitive_cone_add, vertices=32, radius1=r1, radius2=0.05, depth=L, location=p + d * (L / 2))
            c.rotation_euler = rot; c.data.materials.append(m); c.visible_shadow = False; c.name = PLUME_TAG + 'flame'
        for k in range(6):
            sm = obj_from_op(bpy.ops.mesh.primitive_ico_sphere_add, subdivisions=2, radius=exit_r * (2.2 + k * 1.1),
                             location=p + d * (plume_len * (0.9 + 0.45 * k)))
            sm.data.materials.append(smoke_mat); sm.name = PLUME_TAG + 'smoke'

KEEL = -10.84
s45 = math.sqrt(0.5)

def build_nozzles():
    # main launch booster: one large nozzle on the keel, aft, exhausting 45 deg down and back
    recessed_nozzle((0, -24.0, KEEL), (0, -s45, -s45), 3.2, 1.3, 0.55, 28, 'aft')
    # main landing booster: one large nozzle on the keel, forward, exhausting 45 deg down and forward
    recessed_nozzle((0, 14.0, KEEL), (0, s45, -s45), 3.0, 1.15, 0.5, 24, 'fwd')
    # small boosters low on the hull sides, one of each per side:
    #   front pair: down, outboard and forward (landing burn)
    #   midship two per side: down and outboard, the sustainers, lit for the whole flight
    #   rear pair: down, outboard and aft (launch)
    for side in (-1, 1):
        recessed_nozzle((side * 3.0, 23.0, -4.4), Vector((side * 0.65, 0.5, -0.55)).normalized(), 1.2, 0.45, 0.2, 8, 'fstab')
        for y in (-5.0, 3.0):
            recessed_nozzle((side * 3.2, y, -9.0), (side * s45, 0, -s45), 1.2, 0.45, 0.2, 8, 'sus')
        recessed_nozzle((side * 3.2, -13.0, -9.0), Vector((side * 0.6, -0.5, -0.62)).normalized(), 1.2, 0.45, 0.2, 8, 'rstab')

# ---------- environment ----------
world = bpy.data.worlds.new('Sky'); scene.world = world
wn = world.node_tree; bg = wn.nodes['Background']
sky = wn.nodes.new('ShaderNodeTexSky')
wn.links.new(sky.outputs['Color'], bg.inputs['Color']); bg.inputs['Strength'].default_value = 0.25
sun = bpy.data.lights.new('Sun', 'SUN'); sun.energy = 4.0; sun.angle = math.radians(1.0)
so_ = bpy.data.objects.new('Sun', sun); link(so_); so_.rotation_euler = Euler((math.radians(50), 0, math.radians(140)))

bpy.ops.mesh.primitive_plane_add(size=400000, location=(0, 0, -70))
sea = bpy.context.active_object
sm = bpy.data.materials.new('Sea'); st = sm.node_tree; sb = st.nodes['Principled BSDF']
sb.inputs['Base Color'].default_value = (0.02, 0.11, 0.16, 1); sb.inputs['Roughness'].default_value = 0.08
nz = st.nodes.new('ShaderNodeTexNoise'); nz.inputs['Scale'].default_value = 0.6
bump = st.nodes.new('ShaderNodeBump'); bump.inputs['Strength'].default_value = 0.25
st.links.new(nz.outputs['Fac'], bump.inputs['Height']); st.links.new(bump.outputs['Normal'], sb.inputs['Normal'])
sea.data.materials.append(sm)

# the whole ship as one rig so it can be pitched into the jump
rig = bpy.data.objects.new('Rig', None); link(rig)

def parent_all():
    for o in scene.objects:
        if o not in (rig, sea, so_) and o.type in ('MESH',) and o.parent is None:
            o.parent = rig

scene.render.engine = 'BLENDER_EEVEE'
scene.render.resolution_x, scene.render.resolution_y = 1920, 1080
scene.view_settings.view_transform = 'AgX'
try:
    scene.eevee.use_volumetric_shadows = True
except Exception:
    pass

cam_data = bpy.data.cameras.new('Cam'); cam_data.clip_end = 300000; cam = bpy.data.objects.new('Cam', cam_data); link(cam); scene.camera = cam

def look(cam, at):
    d = Vector(at) - cam.location
    cam.rotation_euler = d.to_track_quat('-Z', 'Y').to_euler()

def clear_plumes():
    for o in list(scene.objects):
        if o.name.startswith(PLUME_TAG):
            bpy.data.objects.remove(o, do_unlink=True)

def shot(state, pitch_deg, cam_loc, lens, name, target=(0, -4, -4)):
    clear_plumes()
    rig.rotation_euler = (0, 0, 0)
    bpy.context.view_layer.update()
    plumes(state)
    parent_all()
    rig.rotation_euler = (math.radians(pitch_deg), 0, 0)
    cam.location = cam_loc; cam_data.lens = lens
    look(cam, target)
    scene.render.filepath = os.path.join(OUT, name)
    bpy.ops.render.render(write_still=True)

build_nozzles()
# coast: only the midship sustainers
shot('coast', 2, (95, -10, -20), 30, 'shard_jump_coast.png', (0, -3, -8))
# 1: launch, aft mains and stabilizers lit, low three-quarter view from the side
shot('boost', 12, (95, -70, -22), 32, 'shard_jump_boost.png', (0, -12, -8))
# 2: landing, forward mains and stabilizers lit
shot('retro', -6, (95, 55, -24), 32, 'shard_jump_retro.png', (0, 4, -8))
# 3: belly layout, boosters cold, from below
shot('off', 0, (30, 6, -58), 30, 'shard_jump_belly.png', (0, -3, -9))
# 4: close up looking into the aft main nozzle and the stabilizers
shot('off', 0, (2, -37, -24), 34, 'shard_jump_nozzle_closeup.png', (0, -24.5, -11.5))
