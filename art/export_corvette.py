# Exports the Shard (Corvette1) meshes and textures from the game's resources.assets for concept renders.
import UnityPy, os, sys
src=sys.argv[1]; out=sys.argv[2]; os.makedirs(out,exist_ok=True)
env=UnityPy.load(src)
n=0
for o in env.objects:
    if o.type.name not in('Mesh','Texture2D'): continue
    d=o.read()
    name=getattr(d,'m_Name','')
    if not name.lower().startswith('corvette1'): continue
    if o.type.name=='Mesh':
        if 'colmesh' in name.lower(): continue
        open(os.path.join(out,name+'.obj'),'w').write(d.export()); n+=1
    else:
        d.image.save(os.path.join(out,name+'.png')); n+=1
    print(o.type.name,name)
print(n,'files')
