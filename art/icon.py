# Draws configurator/m933.ico, the app's icon: a mouse outline with a red wheel on a dark tile (BMP entries for small sizes, PNG for 256).
# Needs Python with Pillow.  Usage: python art/icon.py configurator/m933.ico
import io, struct, sys
from PIL import Image, ImageDraw
def draw(n):
    k=8; s=n*k; im=Image.new('RGBA',(s,s),(0,0,0,0)); d=ImageDraw.Draw(im)
    u=s/32
    d.rounded_rectangle((0,0,s-1,s-1),radius=7*u,fill=(27,27,29,255))
    w=max(2*u, 1.5*k)
    d.rounded_rectangle((8.5*u,4.5*u,23.5*u,27.5*u),radius=7.5*u,outline=(229,225,228,255),width=round(w))
    d.rounded_rectangle((14.4*u,8.6*u,17.6*u,15*u),radius=1.6*u,fill=(230,30,42,255))
    return im.resize((n,n),Image.LANCZOS)
ent=[]
for n in (16,20,24,32,40,48,64,256):
    im=draw(n)
    if n==256: b=io.BytesIO(); im.save(b,'PNG'); data=b.getvalue()
    else:
        px=im.load(); rows=b''.join(bytes((px[x,y][2],px[x,y][1],px[x,y][0],px[x,y][3])) for y in range(n-1,-1,-1) for x in range(n))
        mask=b'\0'*(((n+31)//32*4)*n)
        data=struct.pack('<IiiHHIIiiII',40,n,n*2,1,32,0,len(rows)+len(mask),0,0,0,0)+rows+mask
    ent.append((n,data))
off=6+16*len(ent); head=struct.pack('<HHH',0,1,len(ent)); body=b''
for n,data in ent:
    head+=struct.pack('<BBBBHHII',n%256,n%256,0,0,1,32,len(data),off+len(body)); body+=data
open(sys.argv[1],'wb').write(head+body)
