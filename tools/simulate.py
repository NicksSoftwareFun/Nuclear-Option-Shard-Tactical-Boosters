# Point-mass replay of ShardJumper's guidance (50 Hz), to check boost, coast, retro and descent.
import math, sys
import numpy as np
G=9.81; MAXA=4*G; PLAN=10; FLOAT=4; BRAKE=0.7; TOUCH=6; ARC=0.125; dt=0.02
def plan(d, y0=FLOAT, y1=PLAN):
    apex=max(y0,y1)+d*ARC
    T=math.sqrt(2*(apex-y0)/G)+math.sqrt(2*(apex-y1)/G)
    vz=math.sqrt(2*G*(apex-y0)); vh=d/T
    burn=math.hypot(vz,vh)/MAXA
    return apex,T,T+0.5*burn
def run(d, airlift=0.06):
    p=np.array([0.,FLOAT,0.]); v=np.zeros(3); g=np.array([0,-G,0])
    aim=np.array([0.,FLOAT,d]); land=np.array([0.,0.,d])
    apex,T,arr=plan(d); t=0; phase='Boost'; ps=0; maxa=0; maxy=0; log=[]
    while t<400:
        a=np.zeros(3)
        if phase in('Boost','Coast'):
            tgo=max(arr-t,2); vreq=(aim-p-0.5*g*tgo*tgo)/tgo; dv=vreq-v
            if phase=='Boost':
                a=dv/0.4; n=np.linalg.norm(a); a=a if n<=MAXA else a/n*MAXA
                if (np.linalg.norm(dv)<1 and p[1]>15) or t-ps>60: phase='Coast'; ps=t; log.append(('Coast',t,p.copy(),v.copy()))
            else:
                a=dv/2; n=np.linalg.norm(a); a=a if n<=0.3*G else a/n*0.3*G
                ta=aim-p; dd=np.linalg.norm(ta); va=v@ta/dd
                if v[1]<0 and va>0 and va*va/(2*dd)>=BRAKE*MAXA: phase='Retro'; ps=t; log.append(('Retro',t,p.copy(),v.copy()))
        elif phase=='Retro':
            ta=aim-p; dist=np.linalg.norm(ta)
            u=ta/max(dist,1); va=v@u; vp=v-va*u
            a=-max(va*va-TOUCH**2,0)/(2*max(dist,1))*u - vp/0.5 - g; n=np.linalg.norm(a); a=a if n<=MAXA else a/n*MAXA
            if p[1]<FLOAT+2 or t-ps>90: log.append(('Splash',t,p.copy(),v.copy())); break
        maxa=max(maxa,np.linalg.norm(a)); maxy=max(maxy,p[1])
        v=v+(a+g+np.array([0,airlift,0]))*dt; p=p+v*dt; t+=dt
    print(f"\n{d/1000:.0f} km: planned apex {apex:.0f} flight {T:.0f}s; reached apex {maxy:.0f}, peak thrust {maxa/G:.2f} g")
    for ph,tt,pp,vv in log: print(f"  {ph:8s} t={tt:6.1f}s pos=({pp[0]:.0f},{pp[1]:.0f},{pp[2]:.0f}) v=({vv[0]:.1f},{vv[1]:.1f},{vv[2]:.1f})")
    print(f"  splash miss {math.hypot(p[0]-land[0],p[2]-land[2]):.1f} m, speed {np.linalg.norm(v):.1f} m/s, retro burn {log[-1][1]-log[-2][1]:.1f} s")
for d in (3000,10000,20000,40000): run(d)
