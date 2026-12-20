# Places the exported Shard parts with the transforms from the Corvette1 prefab and writes one OBJ in Blender axes
# (Blender x = Unity -x? no: Blender (x, y, z) = Unity (x, z, y); UnityPy's OBJ has x negated, undone here).
import re, sys, os, numpy as np
P=sys.argv[1]; SRC=sys.argv[2]; OUT=sys.argv[3]
txt=open(P,encoding='utf-8').read()
docs=re.split(r'\n--- !u!(\d+) &(\d+)',txt)
objs={}
for i in range(1,len(docs),3): objs[docs[i+1]]=(docs[i],docs[i+2])
names={}; tr={}
for fid,(cls,body) in objs.items():
    if cls=='1': names[fid]=re.search(r'm_Name: (.*)',body).group(1).strip()
    if cls=='4':
        go=re.search(r'm_GameObject: \{fileID: (\d+)',body).group(1)
        fa=re.search(r'm_Father: \{fileID: (\d+)',body).group(1)
        f=lambda k: [float(x) for x in re.search(k+r': \{x: ([-\d.e]+), y: ([-\d.e]+), z: ([-\d.e]+)(?:, w: ([-\d.e]+))?',body).groups() if x is not None]
        tr[fid]=dict(go=go,father=fa,p=f('m_LocalPosition'),r=f('m_LocalRotation'),s=f('m_LocalScale'))
def mat(t):
    x,y,z,w=t['r']; R=np.array([[1-2*(y*y+z*z),2*(x*y-z*w),2*(x*z+y*w)],[2*(x*y+z*w),1-2*(x*x+z*z),2*(y*z-x*w)],[2*(x*z-y*w),2*(y*z+x*w),1-2*(x*x+y*y)]])
    M=np.eye(4); M[:3,:3]=R*np.array(t['s']); M[:3,3]=t['p']; return M
def world(fid):
    t=tr[fid]; M=mat(t)
    return M if t['father']=='0' else world(t['father'])@M
byname={names[t['go']]:fid for fid,t in tr.items()}
out=open(OUT,'w'); vo=to=0
for part in ['bow1','bow2','bridge','sideL','sideR','stern1','stern1b','stern2','turret_F','cannon_F','turret_R','cannon_R']:
    f=os.path.join(SRC,'corvette1_'+part+'.obj')
    if part not in byname or not os.path.exists(f): print('skip',part); continue
    M=world(byname[part]); V=[];T=[];F=[]
    for l in open(f):
        a=l.split()
        if not a: continue
        if a[0]=='v': V.append([-float(a[1]),float(a[2]),float(a[3])])
        elif a[0]=='vt': T.append(a[1:3])
        elif a[0]=='f': F.append([x.split('/') for x in a[1:]])
    V=np.array(V); W=(M@np.c_[V,np.ones(len(V))].T).T[:,:3]
    out.write(f'o {part}\n')
    for x,y,z in W: out.write(f'v {x:.5f} {z:.5f} {y:.5f}\n')
    for u,v in T: out.write(f'vt {u} {v}\n')
    for fc in F:
        out.write('f '+' '.join(f'{int(a[0])+vo}/{int(a[1])+to}' for a in fc)+'\n')
    vo+=len(V); to+=len(T)
    print(part,'verts',len(V),'world pos',np.round(M[:3,3],2))
