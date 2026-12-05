"""Verify native raster layouts, prediction, palette order, bitfields and bitmap wrappers."""
from pathlib import Path
import struct
import sys
import zipfile

from PIL import Image

from animation_archive_folder_ports import big_bits
from compressed_archive_folder_ports import PNG, sha
from graphics_container_folder_ports import blob
from layered_still_folder_ports import join_rows
from legacy_archive_folder_ports import pack, reserve
from legacy_audio_folder_ports import half
from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read


def split_tokens(data,bits,base):
    commands=[]
    wire=bytearray()
    pos=0
    while pos<len(data):
        count=1
        if pos>0 and data[pos]==data[pos-1]:
            while count<(1<<bits)+base-1 and pos+count<len(data) and data[pos+count]==data[pos]:
                count+=1
        if count>=max(base,3):
            commands.append(1)
            wire+=half(count-base)
            pos+=count
        else:
            commands.append(0)
            wire.append(data[pos])
            pos+=1
    encoded=bytes(sum(v<<i for i,v in enumerate(commands[start:start+8])) for start in range(0,len(commands),8))
    return len(commands),encoded,wire


def build(root):
    root.mkdir(parents=True,exist_ok=False)
    owners=read(root.parent/'图像第二十六批类型.json')
    rows=[]

    def write(rel,data):
        path=root/rel
        path.parent.mkdir(parents=True,exist_ok=True)
        path.write_bytes(data)

    def emit(tag,ext,data,image,variant):
        image=image.convert('RGBA')
        key=f'indexed_{len(rows):02d}'
        folder=Path('文件夹')/key
        source=folder/('frame'+ext)
        target=Path('预期像素')/(key+'.png')
        write(source,data)
        write(target,blob(image))
        rows.append(dict(id=key,tag=tag,owner=owners[tag],selected=folder.as_posix(),source=source.as_posix(),
                         canonical=target.as_posix(),canonicalOwner=PNG,expectedPixels=sha(image.tobytes()),
                         width=image.width,height=image.height,variant=variant,sourceSha256=sha(data),
                         sample='构造文件',origin=None,entries=1))

    w,h=8,4
    rgb=Image.new('RGB',(w,h))
    rgb.putdata([((i*29+36)&255,(i*37+18)&255,(i*31+19)&255) for i in range(w*h)])
    rgba=rgb.copy()
    rgba.putalpha(Image.frombytes('L',(w,h),bytes((i*11+67)&255 for i in range(w*h))))
    plane=bytes((i*13+1)&255 for i in range(w*h))
    palette=[((17*i+5)&255,(19*i+12)&255,(15*i+21)&255) for i in range(256)]
    pal_bgrx=bytes(x for r,g,b in palette for x in (b,g,r,0))
    pal_rgbx=bytes(x for r,g,b in palette for x in (r,g,b,0))
    pal_rgb=bytes(x for rgb in palette for x in rgb)

    def palette_image(size,indices,colors=palette):
        image=Image.new('RGB',size)
        image.putdata([colors[i] for i in indices])
        return image

    for depth in (8,24):
        prefix=reserve(0x420,{0:b'IES2',8:pack(w,h,depth),32:pal_rgbx if depth==8 else bytes(1024)})
        raw=plane if depth==8 else rgb.tobytes('raw','BGR')+rgba.getchannel('A').tobytes()
        emit('IES','.ies',prefix+raw,palette_image((w,h),plane) if depth==8 else rgba,
             'RGBX 调色板' if depth==8 else '真彩与独立八位透明度')

    def grb_case(depth,width,choices):
        modes=[x[0] for x in choices]
        stride=len(choices[0][1])
        offsets=[[0,-1,-stride,-stride-1],[0,-1,-2,-3],
                 [0,-stride,-2*stride,-3*stride],[0,-stride-1,-stride,-stride+1]]
        controls=bytearray()
        data=bytearray()
        output=bytearray()
        for mode,commands in choices:
            for start in range(0,len(commands),4):
                chunk=commands[start:start+4]
                controls.append(sum(v<<(6-2*i) for i,v in enumerate(chunk)))
                for c in chunk:
                    if c:
                        output.append(output[len(output)+offsets[mode][c]])
                    else:
                        v=(31*len(output)+29)&255
                        output.append(v)
                        data.append(v)
        colors=1<<depth
        color_at=24+colors*4
        bits=color_at+len(choices)
        header=pack(depth)+half(width,len(choices))+pack(bits,0,bits+len(controls),0)
        samples=[]
        for y in range(len(choices)-1,-1,-1):
            line=output[y*stride:(y+1)*stride]
            if depth==8:samples.extend(line[:width])
            else:samples.extend((line[x//8]>>(7-(x&7)))&1 for x in range(width))
        return header+pal_bgrx[:colors*4]+bytes(modes)+controls+data,palette_image((width,len(choices)),samples)

    cases=[(1,13,[(1,[0,0,0,1]),(0,[2,2,0,3])]),
           (8,5,[(1,[0,0,0,1,0,2,3,1]),(0,[2,2,0,3,1,0,2,2]),
                 (2,[1,2,1,2,1,2,1,2]),(3,[2,1,3,2,1,1,3,2])])]
    for depth,width,c in cases:
        data,im=grb_case(depth,width,c)
        emit('GRB','.grb',data,im,f'{depth} 位配色、倒序行与行预测模式')

    a,b,c=(7,19,25),(57,81,99),(111,124,148)
    r=(27,35,176)
    black=(0,0,0)
    out=[a,b,c,black,black,r,r,r]
    body=bytes((2,*a,*b,*c,0x81,0xc1,*r,0xe1,0xe3,0xf8,2,1,0xfb))+half(2,3)
    out.extend((out[0],out[2]))
    for _ in range(6):out.append(out[-3])
    img=Image.frombytes('RGB',(8,2),bytes(x for color in out for x in color),'raw','BGR')
    prefix=reserve(44,{0:b'METAL',16:pack(40),21:b'\x01',32:pack(8,2,5)})
    emit('MTL','.mtl',prefix+b'clip\0'+pack(12,1)+bytes(24)+body,img,
         '字面色、空区、重复色、临近引用、8/16 位距离和长度')

    for version,depth in ((1,8),(2,16),(2,32),(3,24)):
        size=(8,4)
        if depth==8:
            pixels=plane+pal_rgb
            img=palette_image(size,plane)
        elif depth==16:
            choices=(0xf800>>1,0x03e0,31,0x7fff,0,0,0,0)*4
            pixels=half(*choices)
            img=Image.new('RGB',size)
            def rgb565(v):
                r=(v>>11)&31
                g=(v>>5)&63
                b=v&31
                return ((r<<3)|(r>>2),(g<<2)|(g>>4),(b<<3)|(b>>2))
            img.putdata([rgb565(v) for v in choices])
        else:
            img=Image.new('RGB',size)
            img.putdata([(0,0,0)]*11+[(77,146,88)]*8+[(255,200,251)]*13)
            pixels=img.convert('RGBA').tobytes('raw','BGRA') if depth==32 else img.tobytes('raw','BGR')
        header=b'GR'+bytes((48+version,))+half(depth)+pack(*size)
        if version==1:wire=pixels
        else:
            count,flag,stored=split_tokens(pixels,3 if version==3 else 5,1)
            wire=pack(len(pixels),count)+flag+pack(len(stored))+stored
        emit('GR3','.grp',header+wire,img,f'GR{version} 的 {depth} 位像素')

    img=Image.new('RGB',(8,4),(103,72,35))
    bmp=blob(img,'BMP')
    tgf=pack(len(bmp),6)+bytes((0,32))+bmp[:32]+bytes((1,3))+bmp[32:50]
    tgf+=bytes((0,4))+bmp[50:54]+bytes([16])+bmp[54:60]
    emit('TGF','.tgf',tgf,img,'单字节计数、块字面及等块重复的完整 BMP')

    data=bytes((7,0x80,2,22,71,123,0x87))+half(2)+bytes((4,13,16,23,67,78))
    indices=[7]*4+[22,71]+[123]*13+[13,16,23,67,78]
    for size,case,expected in (
        ((8,3),data,indices),
        ((16,9),bytes([17,127])+half(0)+bytes((i*11)&255 for i in range(128))+bytes([0x87])+half(5),
         [17]+[(i*11)&255 for i in range(128)]+[(127*11)&255]*15)
    ):
        head=pack(0x9a925a98)+b'8_00'+pack(*size,0)
        emit('RC8','.rc8',head+pal_rgb+case,palette_image(size,expected),
             '短字面及可变参考长度' if size[0]==8 else '扩展字面和扩展回引')

    cmds=[[0x01,0x00],[0x44,0x00],[0x44,0x11],[0x44,0x10]]
    weights=(0,2,4,8,8)
    samples=[]
    planes=[]
    for lane in range(3):
        plane=bytearray()
        memory=[0,0]
        flag=0
        delta=bytearray()
        data=bytearray()
        for y,line in enumerate(cmds):
            for x,cmd in enumerate(line):
                if memory[x]!=cmd:
                    flag|=128>>(y*2+x)
                    delta.append(memory[x]^cmd)
                    memory[x]=cmd
                for c in (cmd>>4,cmd&15):
                    if c==0:
                        v=(13+len(plane)*(11+lane)+19*lane)&255
                        pair=bytes([v,(v+16+lane)&255])
                        data+=pair
                    else:
                        at=len(plane)-weights[c]
                        pair=plane[at:at+2]
                    assert len(pair)==2
                    plane+=pair
        samples.append(plane)
        planes.append(pack(2,4,1,1+len(delta),len(data))+bytes([flag])+delta+data)
    raw=bytes(v for pixel in zip(*samples) for v in pixel)
    img=Image.frombytes('RGB',(8,4),raw,'raw','BGR')
    emit('PMG','.pmg',b''.join(planes),img,'三色平面、跨行的 XOR 控制字与相对字参考')

    w,h=5,3
    base=Image.new('RGB',(w,h))
    base.putdata([(0,0,0)]*5+[(155,155,155)]*5+[(253,254,255)]*5)
    colors=join_rows(base,'BGR',4,True)
    for mask in (False,True):
        _,flags,body=split_tokens(colors,4 if mask else 3,3)
        first=32
        flag_at=first+len(body)
        if mask:
            img=base.convert('RGBA')
            alpha=Image.frombytes('L',(w,h),bytes([147]*5+[33]*5+[211]*5))
            img.putalpha(alpha)
            _,alpha_flag,alpha_body=split_tokens(join_rows(alpha,'L',1,True),7,3)
            alpha_at=flag_at+len(flags)
        else:
            img=base
            alpha_flag=alpha_body=b''
            alpha_at=0
        header=b'BCF\0'+half(w,h)+pack(16)+bytes((int(mask),4,0,0))+pack(first,flag_at,alpha_at,alpha_at+len(alpha_body))
        emit('BCF','.bcf',header+body+flags+alpha_body+alpha_flag,img,
             '不同位宽的颜色和透明度回引' if mask else '四字节行距、独立控制位和颜色字典')

    def cmp_body(data):
        fields=[]
        cur=0
        while cur<len(data):
            if data[cur:cur+8]==b' '*8:
                fields.extend(((0,1),(0x400,11),(6,4)))
                cur+=8
            else:
                fields.extend(((1,1),(data[cur],8)))
                cur+=1
        return big_bits(fields)

    for w in (8,5):
        img=Image.new('RGB',(w,4),(32,32,32))
        encoded=blob(img,'BMP')
        if w==5:
            raster=img.tobytes('raw','BGR')
            encoded=bytearray(encoded[:54]+raster)
            struct.pack_into('<I',encoded,2,len(encoded))
            struct.pack_into('<I',encoded,34,len(raster))
        stored=cmp_body(encoded)
        emit('GCP','.gcp',b'CMP1'+pack(len(encoded),len(stored))+stored,img,
             '普通 BMP 与空格预填字典' if w==8 else '紧密打包的奇宽 BMP')

    mixed=root/'混合封包'
    mixed.mkdir()
    with zipfile.ZipFile(mixed/'pictures.zip','w',zipfile.ZIP_DEFLATED) as f:
        for case in rows:
            path=root/case['source']
            f.write(path,case['id']+'/'+path.name)
    write(Path('反例')/'short.bcf',b'BCF\0'+bytes(31))
    assert set(owners)=={c['tag'] for c in rows}
    dump(root/'图片样本.json',rows)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        build(root)
    else:
        verify(root,Path(sys.argv[3]),sys.argv[4:])
