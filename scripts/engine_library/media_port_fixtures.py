"""Reference images and PCM for BlueBox media reader regression."""
import hashlib
import json
import struct
import sys
from io import BytesIO
from pathlib import Path
from zipfile import ZipFile


def build(root):
    good,bad=root/'输入',root/'反例'
    good.mkdir(parents=True,exist_ok=True)
    bad.mkdir(parents=True,exist_ok=True)
    cases=[]
    def write(name,blob,decoded,**values):
        (good/name).write_bytes(blob)
        (bad/name).write_bytes(blob[:11])
        cases.append(dict(source=name,decoded=hashlib.sha256(decoded).hexdigest().upper(),**values))
    for channels in (1,3,4):
        for packed,top in ((False,False),(True,True)):
            w,h=4,3
            rows=[[bytes([(19*y+3*x+1+9*i)%256 for i in range(channels)]) for x in (0,0,2,3)] for y in range(h)]
            rgba=b''.join(p*3+b'\xff' if channels==1 else p+b'\xff' if channels==3 else p for row in rows for p in row)
            typ=(3 if channels==1 else 2)+(8 if packed else 0)
            head=struct.pack('<BBB5xHHHHBB',2,0,typ,0,0,w,h,channels*8,32*top+(8 if channels==4 else 0))
            data=bytearray(head+b'ID')
            for row in (rows if top else reversed(rows)):
                if packed:data+=bytes([0x81])+row[0]+bytes([1])+row[2]+row[3]
                else:data+=b''.join(row)
            write(f'c{channels}-{typ}.tga',data,rgba,tag='TGA',width=w,height=h)
    def chunk(t,b):return t+struct.pack('>I',len(b))+b+bytes(len(b)%2)
    for bits,channels,rate in [(16,1,22050),(16,2,44100),(24,1,48000),(32,2,32000)]:
        width=bits//8;frames=5
        vals=[(0,1,-2,321,-220)[i%5] for i in range(frames*channels)]
        big=b''.join(v.to_bytes(width,'big',signed=True) for v in vals)
        little=b''.join(v.to_bytes(width,'little',signed=True) for v in vals)
        exp=rate.bit_length()-1;comm=struct.pack('>HIHHQ',channels,frames,bits,16383+exp,rate<<(63-exp))
        items=b'AIFF'+chunk(b'ANNO',b'odd')+chunk(b'COMM',comm)+chunk(b'SSND',bytes(8)+big)
        write(f'pcm-{bits}-{rate}.aif',b'FORM'+struct.pack('>I',len(items))+items,little,
              tag='AIFF',rate=rate,channels=channels,bits=bits,frames=frames)
    (root/'期望.json').write_text(json.dumps(cases,ensure_ascii=False,indent=2),encoding='utf-8')
    d=root/'包内输入';d.mkdir(exist_ok=True)
    with ZipFile(d/'media.zip','w') as outer:
        for case in cases:outer.write(good/case['source'],arcname='nested/'+case['source'])
    return cases

if __name__=='__main__': print(len(build(Path(sys.argv[1]))))
