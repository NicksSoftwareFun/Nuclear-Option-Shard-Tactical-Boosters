"""Builds the Shard jump booster test mission on Heartland: two Boscali Shards west of a 480 m ridge.
Shard Alpha jumps over the ridge by itself 45 s in (a JUMP waypoint); Shard Bravo is for J + right-click orders."""
import json,math,copy,os,sys
R='X:/Nuclear Option Mods/'; sys.path.insert(0,R+'cold-front-reference')
from terrain import Terrain
T=Terrain(R+'_missions/heartland.npz')
NAME='TEST - Shard Jump Boosters'
m=json.load(open(R+'cold-front-reference/builtin_missions/Free Flight - Heartland.json',encoding='utf-8-sig'))
tpl=[s for s in m['ships'] if s['type']=='Corvette1'][0]
yawq=lambda d:{'x':0.0,'y':math.sin(math.radians(d)/2),'z':0.0,'w':math.cos(math.radians(d)/2)}
v=lambda x,y,z:{'x':round(x,3),'y':round(y,3),'z':round(z,3)}
A=(-8878.0,35412.0); B=(-226.0,37176.0)
hdg=math.degrees(math.atan2(B[0]-A[0],B[1]-A[1]))
def ship(name,x,z,wps):
    s=copy.deepcopy(tpl); s.update({'faction':'Boscali','UniqueName':name,'globalPosition':v(x,tpl['globalPosition']['y'],z),
        'rotation':yawq(hdg),'holdPosition':True,'skill':1.0,'waypoints':wps}); return s
m['ships']=[ship('Shard Alpha',A[0],A[1],[{'position':v(B[0],0,B[1]),'objective':'JUMP Over the Ridge'}]),
            ship('Shard Bravo',A[0]-600*math.cos(math.radians(hdg)),A[1]+600*math.sin(math.radians(hdg)),[])]
m['aircraft']=[]; m['vehicles']=[]
s=m['missionSettings']; s['description']=('Test of the Shard jump boosters. Shard Alpha jumps east over the ridge on its own 45 seconds in. '
  'Shard Bravo waits for you: open the map, select it, hold J and right-click deep water 3 to 40 km away. No enemies.')
cx,cz=A[0]-900*math.sin(math.radians(hdg))+500*math.cos(math.radians(hdg)),A[1]-900*math.cos(math.radians(hdg))-500*math.sin(math.radians(hdg))
cyaw=math.degrees(math.atan2(A[0]-cx,A[1]-cz))
cam={'IsOverride':True,'Value':{'Position':v(cx,120,cz),'Rotation':yawq(cyaw)}}
s['cameraStartPosition']=cam
for f in m['factions']:
    f['cameraStartPosition']=copy.deepcopy(cam)
    if f['factionName']=='Primeva': f['preventJoin']=True
m['objectives']=[{'Type':'None','UniqueName':'Mission Start','Faction':'','DisplayName':'','Hidden':True,'Outcomes':['Start Countdown']},
 {'Type':'WaitSeconds','UniqueName':'Countdown','Faction':'Boscali','DisplayName':'Shard Alpha jumps','Hidden':False,'Outcomes':['Start Jump'],'seconds':45.0},
 {'Type':'WaitSeconds','UniqueName':'JUMP Over the Ridge','Faction':'Boscali','DisplayName':'JUMP Over the Ridge','Hidden':True,'Outcomes':[],'seconds':600.0}]
m['outcomes']=[{'Type':'StartObjective','UniqueName':'Start Countdown','objectivesToStart':['Countdown']},
               {'Type':'StartObjective','UniqueName':'Start Jump','objectivesToStart':['JUMP Over the Ridge']}]
out=R+'_missions/'+NAME; os.makedirs(out,exist_ok=True)
json.dump(m,open(f'{out}/{NAME}.json','w',encoding='utf8'),indent=2); json.dump({'FileName':NAME},open(out+'/meta.json','w'),separators=(',',':'))
for sh in m['ships']: p=sh['globalPosition']; print(sh['UniqueName'],p,'ground',round(T.h(p['x'],p['z']) or -1000))
print('ridge top',max(T.h(A[0]+(B[0]-A[0])*i/80,A[1]+(B[1]-A[1])*i/80) or -1000 for i in range(81)),'hdg',round(hdg,1))
