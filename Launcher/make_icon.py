"""Generate the launcher icon from original vector-style geometry; no external assets."""
import math, struct, zlib
from pathlib import Path

NAVY=(14,32,45,255)
GOLD=(239,187,97,255)
BORDER=(58,94,105,255)

def line_dist(x,y,a,b):
    vx,vy=b[0]-a[0],b[1]-a[1]
    t=max(0,min(1,((x-a[0])*vx+(y-a[1])*vy)/(vx*vx+vy*vy)))
    return math.hypot(x-a[0]-vx*t,y-a[1]-vy*t)

def triangle(x,y,a,b,c):
    def sign(p,q): return (x-q[0])*(p[1]-q[1])-(p[0]-q[0])*(y-q[1])
    d=[sign(a,b),sign(b,c),sign(c,a)]
    return not(any(v<0 for v in d) and any(v>0 for v in d))

def pixel(x,y):
    # Rounded badge, subtly outlined around a solid midnight fill.
    d=math.hypot(max(abs(x-.5)-.32,0),max(abs(y-.5)-.32,0))
    if d>.15:return (0,0,0,0)
    color=BORDER if d>.125 else NAVY
    # Anchor ring, stock and shank.
    r=math.hypot(x-.5,y-.23)
    anchor=.048<r<.088 or line_dist(x,y,(.5,.30),(.5,.75))<.035 or line_dist(x,y,(.32,.42),(.68,.42))<.027
    # Swept flukes drawn with three-segment symmetrical curves.
    points=[(.22,.58),(.25,.68),(.34,.77),(.50,.81),(.66,.77),(.75,.68),(.78,.58)]
    anchor=anchor or any(line_dist(x,y,a,b)<.038 for a,b in zip(points,points[1:]))
    anchor=anchor or triangle(x,y,(.15,.59),(.29,.50),(.28,.65)) or triangle(x,y,(.85,.59),(.71,.50),(.72,.65))
    return GOLD if anchor else color

def png(size):
    raw=bytearray()
    for j in range(size):
        raw.append(0)
        for i in range(size):
            acc=[0]*4
            for sy in range(3):
                for sx in range(3):
                    p=pixel((i+(sx+.5)/3)/size,(j+(sy+.5)/3)/size)
                    for k,v in enumerate(p):acc[k]+=v
            raw.extend(round(v/9) for v in acc)
    def chunk(t,data):return struct.pack('>I',len(data))+t+data+struct.pack('>I',zlib.crc32(t+data))
    return b'\x89PNG\r\n\x1a\n'+chunk(b'IHDR',struct.pack('>IIBBBBB',size,size,8,6,0,0,0))+chunk(b'IDAT',zlib.compress(raw,9))+chunk(b'IEND',b'')

sizes=[16,24,32,48,64,128,256]
images=[png(n) for n in sizes]
offset=6+16*len(sizes)
header=bytearray(struct.pack('<HHH',0,1,len(sizes)))
for n,img in zip(sizes,images):
    header.extend(struct.pack('<BBBBHHII',n%256,n%256,0,0,1,32,len(img),offset))
    offset+=len(img)
Path(__file__).with_name('HarborWatch.ico').write_bytes(header+b''.join(images))
