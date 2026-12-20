# Replays ShardJumper's planning and guidance in 2D (distance along the line, height).
# Arc: lowest that clears obstacles by CLEAR m (at least ARC x distance), flown under a reduced "effective gravity"
# so the horizontal speed stays near CRUISE; the boosters carry the rest of the weight (sustain burn).
import math
G=9.81; MAXG=2.0; MAXA=MAXG*G; CRUISE=150; TOUCH=6; CLEAR=100; ARC=0.03; dt=0.05
BRAKE=0.8*(MAXA-G)
def geff_for(d,H): T=d/CRUISE; return min(G,8*H/(T*T))
def fly(d,y0,yA,apex,ground):
    n=len(ground)-1; H=apex-max(y0,yA); ge=geff_for(d,H); sus=G-ge
    T=math.sqrt(2*(apex-y0)/ge)+math.sqrt(2*(apex-yA)/ge); vz=math.sqrt(2*ge*(apex-y0)); vh=d/T
    arr=T+0.5*math.hypot(vz,vh)/(MAXA-sus)
    s=0; y=y0; vs=vy=0; t=0; ph='B'; vmax=0; ymax=y0; tb=0; tr=0
    while t<arr+200:
        if ph in 'BC':
            tgo=max(arr-t,2); rs=(d-s)/tgo-vs; ry=(yA-y+0.5*ge*tgo*tgo)/tgo-vy
            if ph=='B':
                a_y=max(-MAXA,min(MAXA,ry/0.4+sus)); rem=math.sqrt(max(0,MAXA*MAXA-a_y*a_y))
                a_s=max(-rem,min(rem,rs/0.4))
                if (math.hypot(rs,ry)<1 and y-y0>15) or t>90: ph='C'; tb=t
            else:
                a_s,a_y=rs/2,ry/2; m=math.hypot(a_s,a_y)
                if m>0.3*G: a_s,a_y=a_s/m*0.3*G,a_y/m*0.3*G
                a_y+=sus
                ds,dy=d-s,yA-y; dist=max(math.hypot(ds,dy),1); vin=(vs*ds+vy*dy)/dist
                if vy<=0 and vin>0 and vin*vin/(2*dist)>=BRAKE: ph='R'; tr=t
        else:
            ds,dy=d-s,yA-y; dist=max(math.hypot(ds,dy),1); us,uy=ds/dist,dy/dist; vin=vs*us+vy*uy
            os_,oy=vs-vin*us,vy-vin*uy; br=max(vin*vin-TOUCH**2,0)/(2*dist)
            a_s,a_y=-br*us-os_/0.5,-br*uy-oy/0.5+G; m=math.hypot(a_s,a_y)
            if m>MAXA: a_s,a_y=a_s/m*MAXA,a_y/m*MAXA
            if y<yA+2 or s>=d: return True,ymax,vmax,t,s,math.hypot(vs,vy),tb,tr,sus/G,vs,vy
        vs+=a_s*dt; vy+=(a_y-G)*dt; s+=vs*dt; y+=vy*dt; t+=dt
        vmax=max(vmax,math.hypot(vs,vy)); ymax=max(ymax,y)
        i=min(max(round(s/d*n),0),n)
        if y<max(ground[i],-1e9) or (ground[i]>0 and y<ground[i]+CLEAR): return (False,)
    return (False,)
def plan(d,ground,y0=4,yA=4):
    base=max(y0,yA); apex=base+max(30,ARC*d)
    while apex<base+20000:
        r=fly(d,y0,yA,apex,ground)
        if r[0]: return r
        apex+=max(20,0.05*(apex-base))
for d,obst in ((3000,None),(3000,(0.5,60)),(5000,(0.5,60)),(10000,None),(10000,(0.4,480)),(20000,None),(40000,None)):
    n=max(8,int(d/50)); g=[-50.0]*(n+1)
    if obst: c=int(obst[0]*n); g[c-1:c+2]=[obst[1]]*3
    r=plan(d,g)
    print(f"{d/1000:4.0f} km obstacle {str(obst):10s}: apex {r[1]:5.0f} m, top {r[2]:4.0f} m/s, boost {r[6]:4.1f}s, retro at {r[7]:5.1f}s, flight {r[3]:5.1f}s, sustain {r[8]:.2f} g, splash fwd {r[9]:4.1f} down {-r[10]:4.1f} m/s, short {d-r[4]:.0f} m")
