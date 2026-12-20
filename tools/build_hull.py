# Builds the Shard hull with flush booster nozzles cut into it, from the game's own meshes (hull.json from dump_hull.py).
# Writes one .bin per changed hull part (Unity local space, the game's two submeshes kept) for the plugin to embed,
# NozzleTable.cs (where each nozzle is and which way it fires), and a preview render.
# Run: blender -b -P build_hull.py -- <hull.json> <texture png> <out dir for .bin> <NozzleTable.cs> <preview png>
import bpy, bmesh, json, math, os, struct, sys
from mathutils import Vector, Matrix, Quaternion

argv = sys.argv[sys.argv.index('--') + 1:]
HULL_JSON, TEX, BIN_DIR, TABLE_CS, PREVIEW = argv[:5]
os.makedirs(BIN_DIR, exist_ok=True)
bpy.ops.wm.read_factory_settings(use_empty=True)
scene = bpy.context.scene
data = json.load(open(HULL_JSON))

# Unity (x, y, z) <-> Blender (x, z, y). The swap mirrors, so Unity's clockwise triangles come out counter-clockwise.
def u2b(v): return Vector((v[0], v[2], v[1]))
def b2u(v): return (v[0], v[2], v[1])

CUT_PARTS = {'bow1', 'bow2', 'sideL', 'sideR', 'stern1', 'stern1b', 'stern2'}
DARK_UV = (0.3462, 0.4004)   # a black block on corvette1_b: the inside of every nozzle

def unity_world(chain):
    m = Matrix.Identity(4)
    for t in reversed(chain):   # root first
        x, y, z, w = t['r']
        m = m @ Matrix.LocRotScale(Vector(t['p']), Quaternion((w, x, y, z)), Vector(t['s']))
    return m

parts = {}
for name, p in data['parts'].items():
    M = unity_world(p['chain'])
    verts = [u2b(M @ Vector(v)) for v in p['verts']]
    R = M.to_3x3().inverted().transposed()
    nrm = [u2b((R @ Vector(n)).normalized()) for n in p['normals']]
    faces, mats = [], []
    for si, sm in enumerate(p['submeshes']):
        for t in sm:
            faces.append((t[0], t[2], t[1])); mats.append(si)   # mirrored by the axis swap: reverse so faces point out
    me = bpy.data.meshes.new(name)
    me.from_pydata(verts, [], faces)
    uvl = me.uv_layers.new(name='UV')
    for poly, mi in zip(me.polygons, mats):
        poly.material_index = mi
        for li in poly.loop_indices:
            uvl.data[li].uv = p['uv'][me.loops[li].vertex_index]
    for k in range(len(p['submeshes'])):
        me.materials.append(bpy.data.materials.get(f'sub{k}') or bpy.data.materials.new(f'sub{k}'))
    me.normals_split_custom_set_from_vertices(nrm)
    ob = bpy.data.objects.new(name, me); scene.collection.objects.link(ob)
    parts[name] = dict(ob=ob, M=M, nsub=len(p['submeshes']), changed=False)
print('loaded', len(parts), 'parts')

def active(o):
    for s in scene.objects: s.select_set(False)
    bpy.context.view_layer.objects.active = o; o.select_set(True)

def add(op, **kw):
    op(**kw); return bpy.context.active_object

def ray(origin, d):
    dg = bpy.context.evaluated_depsgraph_get()
    hit, loc, nrm, idx, ob, mtx = scene.ray_cast(dg, origin, d)
    return (loc, nrm, ob) if hit else (None, None, None)

def trim(ob, planes, d):
    inv = ob.matrix_world.inverted()
    bm = bmesh.new(); bm.from_mesh(ob.data)
    for co, no in planes:
        if no.dot(d) < 0.2: continue
        bmesh.ops.bisect_plane(bm, geom=bm.verts[:] + bm.edges[:] + bm.faces[:], plane_co=inv @ (co - no * 0.01),
                               plane_no=(inv.to_3x3() @ no).normalized(), clear_outer=True)
    bm.to_mesh(ob.data); bm.free()

def uv_all(ob, uv):
    me = ob.data
    if not me.uv_layers: me.uv_layers.new(name='UV')
    me.uv_layers[0].name = 'UV'   # join merges UV layers by name
    for l in me.uv_layers[0].data: l.uv = uv

def nearest_uv(owner, p):
    me = owner.data; inv = owner.matrix_world.inverted(); q = inv @ p
    best = min(me.loops, key=lambda l: (me.vertices[l.vertex_index].co - q).length_squared)
    return tuple(me.uv_layers['UV'].data[best.index].uv)

NOZZLES = []
def nozzle(target, d, depth, exit_r, throat_r, group):
    d = Vector(d).normalized(); rot = d.to_track_quat('Z', 'Y').to_euler()
    p, hn, owner = ray(Vector(target) + d * 12, -d)
    assert p is not None and owner.name in CUT_PARTS, (group, target, owner and owner.name)
    planes = [(p, hn)]
    ax = d.orthogonal().normalized(); ay = d.cross(ax).normalized()
    for k in range(8):
        a = k * math.pi / 4
        off = (ax * math.cos(a) + ay * math.sin(a)) * (exit_r * 1.4)
        l, n, _ = ray(p + off + d * 12, -d)
        if l is not None: planes.append((l, n))
    wall_uv = nearest_uv(owner, p)
    rec = exit_r * 0.8; e = p - d * rec
    # cut the opening (and anything inside the bell's volume) out of the hull
    L0, L1 = depth + 0.3, rec + 6
    cut = add(bpy.ops.mesh.primitive_cylinder_add, vertices=40, radius=exit_r + 0.05, depth=L0 + L1, location=e + d * ((L1 - L0) / 2))
    cut.rotation_euler = rot
    for name, pr in parts.items():
        if name not in CUT_PARTS: continue
        h = pr['ob']; n0 = len(h.data.polygons)
        m = h.modifiers.new('cut', 'BOOLEAN'); m.object = cut; m.operation = 'DIFFERENCE'; m.solver = 'EXACT'
        active(h); bpy.ops.object.modifier_apply(modifier=m.name)
        if len(h.data.polygons) != n0: pr['changed'] = True
    bpy.data.objects.remove(cut, do_unlink=True)
    pieces = []
    # bore wall from the plating in to the bell, coloured like the plating around it
    bore = add(bpy.ops.mesh.primitive_cylinder_add, vertices=40, radius=exit_r, depth=rec * 2, end_fill_type='NOTHING', location=e + d * rec)
    bore.rotation_euler = rot; bpy.context.view_layer.update(); trim(bore, planes, d); uv_all(bore, wall_uv)
    s = bore.modifiers.new('t', 'SOLIDIFY'); s.thickness = 0.06; active(bore); bpy.ops.object.modifier_apply(modifier=s.name)
    pieces.append(bore)
    # the bell, throat deep inside, both faces kept so its inside shows from outside
    bell = add(bpy.ops.mesh.primitive_cone_add, vertices=40, radius1=throat_r, radius2=exit_r, depth=depth, end_fill_type='NOTHING', location=e - d * (depth / 2))
    bell.rotation_euler = rot; bpy.context.view_layer.update(); trim(bell, planes, d); uv_all(bell, DARK_UV)
    s = bell.modifiers.new('t', 'SOLIDIFY'); s.thickness = 0.08; active(bell); bpy.ops.object.modifier_apply(modifier=s.name)
    pieces.append(bell)
    cap = add(bpy.ops.mesh.primitive_circle_add, vertices=40, radius=throat_r * 1.05, fill_type='NGON', location=e - d * (depth + 0.02))
    cap.rotation_euler = rot; uv_all(cap, DARK_UV); pieces.append(cap)
    # join the new pieces into the part the opening is in (hull material, first submesh)
    for pc in pieces:
        for poly in pc.data.polygons: poly.material_index = 0; poly.use_smooth = pc is bell
    active(owner)
    for pc in pieces: pc.select_set(True)
    bpy.ops.object.join()
    parts[owner.name]['changed'] = True
    NOZZLES.append(dict(group=group, exit=b2u(e), throat=b2u(e - d * depth), exhaust=b2u(d), exit_r=exit_r, owner=owner.name))
    print('nozzle', group, 'in', owner.name, 'exit', [round(c, 2) for c in e], 'radius', exit_r)

KEEL = -10.84
s45 = math.sqrt(0.5)
# mains on the keel centreline: stern fires down-aft for the launch, bow fires down-forward for the landing burn
nozzle((0, -24.0, KEEL), (0, -s45, -s45), 3.2, 1.3, 0.55, 'launch_main')
nozzle((0, 14.0, KEEL), (0, s45, -s45), 3.0, 1.15, 0.5, 'landing_main')
for side in (-1, 1):
    # landing pair on the bow facet, down/outboard/forward
    nozzle((side * 3.0, 23.0, -4.4), Vector((side * 0.65, 0.5, -0.55)).normalized(), 1.2, 0.45, 0.2, 'landing')
    # four sustainers at midship, down/outboard, lit the whole flight
    for y in (-5.0, 3.0):
        nozzle((side * 3.2, y, -9.0), (side * s45, 0, -s45), 1.2, 0.45, 0.2, 'sustain')
    # launch pair low aft, down/outboard/aft
    nozzle((side * 3.2, -13.0, -9.0), Vector((side * 0.6, -0.5, -0.62)).normalized(), 1.2, 0.45, 0.2, 'launch')

# ---------- export changed parts in the part's own Unity space ----------
def export(name, pr):
    ob = pr['ob']; Minv = pr['M'].inverted(); R = pr['M'].to_3x3().transposed()  # rotation-only parts: inverse = transpose
    me = ob.data
    me.calc_loop_triangles()
    cn = me.corner_normals
    uvd = me.uv_layers['UV'].data   # booleans add the cutter's own UV layer; ours is the one named UV
    W = ob.matrix_world
    index = {}; P = []; N = []; UV = []; subs = [[] for _ in range(pr['nsub'])]
    for lt in me.loop_triangles:
        tri = []
        for li in lt.loops:
            v = Minv @ Vector(b2u(W @ me.vertices[me.loops[li].vertex_index].co))
            n = (R @ Vector(b2u(cn[li].vector))).normalized()
            uv = uvd[li].uv
            key = (round(v.x, 4), round(v.y, 4), round(v.z, 4), round(n.x, 3), round(n.y, 3), round(n.z, 3), round(uv[0], 4), round(uv[1], 4))
            if key not in index:
                index[key] = len(P); P.append(tuple(v)); N.append(tuple(n)); UV.append((uv[0], uv[1]))
            tri.append(index[key])
        tri = [tri[0], tri[2], tri[1]]   # undo the reversal made on import
        subs[min(lt.material_index, pr['nsub'] - 1)].append(tri)
    with open(os.path.join(BIN_DIR, f'hull_{name}.bin'), 'wb') as f:
        f.write(b'SJH1'); f.write(struct.pack('<ii', len(P), len(subs)))
        for v in P: f.write(struct.pack('<3f', *v))
        for n in N: f.write(struct.pack('<3f', *n))
        for u in UV: f.write(struct.pack('<2f', *u))
        for sm in subs:
            f.write(struct.pack('<i', len(sm) * 3))
            for t in sm: f.write(struct.pack('<3i', *t))
    print('exported', name, len(P), 'verts', [len(s) for s in subs], 'tris')
    return P, N, subs

# winding check: in the game's own data, does cross(b-a, c-a) agree with the vertex normals? ours must agree the same way
def winding_sign(P, N, tris):
    s = 0.0
    for a, b, c in tris:
        pa, pb, pc = Vector(P[a]), Vector(P[b]), Vector(P[c])
        s += (pb - pa).cross(pc - pa).normalized().dot(Vector(N[a]) + Vector(N[b]) + Vector(N[c]))
    return s / max(1, len(tris))

changed = [n for n, pr in parts.items() if pr['changed']]
for name in changed:
    P, N, subs = export(name, parts[name])
    o = data['parts'][name]
    print('  winding', name, 'game', round(winding_sign(o['verts'], o['normals'], o['submeshes'][0]), 3), 'ours', round(winding_sign(P, N, subs[0]), 3))

# ---------- nozzle table for the plugin ----------
def v3(t): return f'new Vector3({t[0]:.3f}f, {t[1]:.3f}f, {t[2]:.3f}f)'
with open(TABLE_CS, 'w') as f:
    f.write('// Generated by tools/build_hull.py: where the nozzles cut into the hull are, in the ship\'s local space.\n')
    f.write('using UnityEngine;\n\nnamespace ShardJump\n{\n    internal static class NozzleTable\n    {\n')
    f.write('        internal enum Group { LaunchMain, LandingMain, Launch, Landing, Sustain }\n\n')
    f.write('        internal struct Nozzle { public Group group; public Vector3 exit, exhaust; public float radius; }\n\n')
    f.write('        internal static readonly string[] HullParts = { ' + ', '.join(f'"{n}"' for n in changed) + ' };\n\n')
    f.write('        internal static readonly Nozzle[] All =\n        {\n')
    gm = dict(launch_main='LaunchMain', landing_main='LandingMain', launch='Launch', landing='Landing', sustain='Sustain')
    for n in NOZZLES:
        f.write(f'            new Nozzle {{ group = Group.{gm[n["group"]]}, exit = {v3(n["exit"])}, exhaust = {v3(n["exhaust"])}, radius = {n["exit_r"]:.2f}f }},\n')
    f.write('        };\n    }\n}\n')
print('changed parts', changed)

# ---------- preview of what the game will get ----------
img = bpy.data.images.load(TEX)
hm = bpy.data.materials.get('sub0'); nt = hm.node_tree
tex = nt.nodes.new('ShaderNodeTexImage'); tex.image = img
nt.links.new(tex.outputs['Color'], nt.nodes['Principled BSDF'].inputs['Base Color'])
world = bpy.data.worlds.new('W'); scene.world = world; world.color = (0.9, 0.95, 1.0)
sun = bpy.data.objects.new('Sun', bpy.data.lights.new('Sun', 'SUN')); scene.collection.objects.link(sun)
sun.data.energy = 4; sun.rotation_euler = (math.radians(130), 0, math.radians(30))
cam = bpy.data.objects.new('Cam', bpy.data.cameras.new('Cam')); scene.collection.objects.link(cam); scene.camera = cam
cam.location = (34, -40, -36); cam.data.lens = 28
cam.rotation_euler = (Vector((0, -5, -8)) - cam.location).to_track_quat('-Z', 'Y').to_euler()
scene.render.engine = 'BLENDER_EEVEE'; scene.render.resolution_x, scene.render.resolution_y = 1600, 900
scene.render.filepath = PREVIEW
bpy.ops.render.render(write_still=True)
