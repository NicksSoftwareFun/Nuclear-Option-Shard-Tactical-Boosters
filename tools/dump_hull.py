# Dumps the Shard (Corvette1) hull meshes exactly as the game stores them (Unity local space), plus each
# part's transform from the Corvette1 prefab, into one JSON for build_hull.py.
# Run with the UnityPy venv: python dump_hull.py <resources.assets> <Corvette1 prefab> <out.json>
import UnityPy, json, re, sys
from UnityPy.helpers.MeshHelper import MeshHandler

ASSETS, PREFAB, OUT = sys.argv[1:4]
PARTS = ['bow1', 'bow2', 'bridge', 'sideL', 'sideR', 'stern1', 'stern1b', 'stern2',
         'turret_F', 'cannon_F', 'turret_R', 'cannon_R']

# prefab transforms
txt = open(PREFAB, encoding='utf-8').read()
docs = re.split(r'\n--- !u!(\d+) &(\d+)', txt)
objs = {docs[i + 1]: (docs[i], docs[i + 2]) for i in range(1, len(docs), 3)}
names, tr = {}, {}
for fid, (cls, body) in objs.items():
    if cls == '1':
        names[fid] = re.search(r'm_Name: (.*)', body).group(1).strip()
    if cls == '4':
        g = lambda k: [float(x) for x in re.search(k + r': \{x: ([-\d.e]+), y: ([-\d.e]+), z: ([-\d.e]+)(?:, w: ([-\d.e]+))?', body).groups() if x is not None]
        tr[fid] = dict(go=re.search(r'm_GameObject: \{fileID: (\d+)', body).group(1),
                       father=re.search(r'm_Father: \{fileID: (\d+)', body).group(1),
                       p=g('m_LocalPosition'), r=g('m_LocalRotation'), s=g('m_LocalScale'))
chain = {}
for fid, t in tr.items():
    c, f = [], fid
    while f != '0':
        c.append(dict(name=names[tr[f]['go']], p=tr[f]['p'], r=tr[f]['r'], s=tr[f]['s']))
        f = tr[f]['father']
    chain[names[t['go']]] = c  # this transform first, root last

env = UnityPy.load(ASSETS)
out = {'parts': {}}
for o in env.objects:
    if o.type.name != 'Mesh':
        continue
    d = o.read()
    part = d.m_Name[len('corvette1_'):] if d.m_Name.startswith('corvette1_') else None
    if part not in PARTS:
        continue
    h = MeshHandler(d); h.process()
    tris = h.get_triangles()
    out['parts'][part] = dict(
        verts=[list(v) for v in h.m_Vertices], normals=[list(v) for v in h.m_Normals],
        uv=[list(v[:2]) for v in h.m_UV0], submeshes=[[list(t) for t in sm] for sm in tris],
        chain=chain[part])
    print(part, len(h.m_Vertices), 'verts', [len(s) for s in tris], 'tris per submesh', 'path', '/'.join(c['name'] for c in reversed(chain[part])))
json.dump(out, open(OUT, 'w'))
