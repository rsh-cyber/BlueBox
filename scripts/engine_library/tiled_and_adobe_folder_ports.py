"""Validate flattened PSD and tile descriptor canvases from a selected folder."""
from pathlib import Path
from io import BytesIO
import hashlib
import struct
import sys
import zipfile

from PIL import Image
from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read


def psd_header(w,h,channels,mode,depth):
    return b'8BPS'+struct.pack('>H6xHIIHH',1,channels,h,w,depth,mode)+bytes(12)


def pack_row(row):
    out=bytearray(b'\x80')
    start=0
    while start<len(row):
        end=start+1
        while end<min(len(row),start+128) and row[end]==row[start]:end+=1
        if end-start>=3:
            out+=bytes((257-(end-start),row[start]))
            start=end
        else:
            end=min(start+3,len(row))
            out.append(end-start-1)
            out+=row[start:end]
            start=end
    return out


def psd_data(head,planes,pitch,height,packed):
    if not packed:return head+b'\0\0'+b''.join(planes)
    rows=[pack_row(channel[y*pitch:(y+1)*pitch]) for channel in planes for y in range(height)]
    return head+b'\0\x01'+b''.join(struct.pack('>H',len(n)) for n in rows)+b''.join(rows)


def encode(image,kind):
    f=BytesIO()
    image.save(f,kind)
    return f.getvalue()


def tile_pattern(w,h,offset):
    img=Image.new('RGBA',(w,h))
    img.putdata([(n*11%256,(n*73+offset)%256,(offset+n//w)%256,40+(19*n+offset)%216) for n in range(w*h)])
    return img


def dpo_header(version,image_size,names,records,tile_size):
    name_table=struct.pack('<H',len(names))+b''.join(n.encode('cp932').ljust(32,b'\0') for n in names)
    header=b'Divided Picture\0'+struct.pack('<8I',1,version,48,4,52,len(name_table),52+len(name_table),0)
    rows=bytearray(struct.pack('<2I',len(records),tile_size))
    for source,x,y,u,v,w,h in records:
        rows+=struct.pack('<8f3H',u,0,0,0,v,0,0,0,source,x,y)
        if version==2:rows+=struct.pack('<2H',w,h)
    return header+struct.pack('<2H',*image_size)+name_table+rows


def create(root):
    root.mkdir(exist_ok=True,parents=True)
    owners=read(root.parent/'图像第三十四批类型.json')
    cases=[]
    def emit(tag,file,source,picture,variant,companions=None,nested=True):
        key=f'case{len(cases)+1:03d}'
        folder=Path('文件夹')/key
        (root/folder).mkdir(exist_ok=True,parents=True)
        path=folder/file
        (root/path).write_bytes(source)
        proof=[]
        for name,data in (companions or {}).items():
            dest=root/folder/name
            dest.parent.mkdir(exist_ok=True,parents=True)
            dest.write_bytes(data)
            proof.append(dict(path=name,sha256=hashlib.sha256(data).hexdigest().upper()))
        png=Path('凭据')/(key+'.png')
        (root/png.parent).mkdir(exist_ok=True)
        picture=picture.convert('RGBA')
        picture.save(root/png)
        cases.append(dict(id=key,tag=tag,owner=owners[tag],source=path.as_posix(),selected=folder.as_posix(),
                          expectedCompanions=proof,nested=nested,canonical=png.as_posix(),sample='构造文件',
                          width=picture.width,height=picture.height,canonicalOwner='GameRes|GameRes.PngFormat',
                          expectedPixels=hashlib.sha256(picture.tobytes()).hexdigest(),
                          sourceSha256=hashlib.sha256(source).hexdigest(),variant=variant,entries=1))

    w,h=16,5
    rgba=tile_pattern(w,h,41)
    rgb=rgba.convert('RGB')
    gray=Image.new('L',(w,h))
    gray.putdata([y*37+(x//6)*5 for y in range(h) for x in range(w)])
    for channels,mode,depth,packed in ((3,3,8,False),(4,3,8,True),(6,3,8,True),(1,1,8,False),(1,1,8,True),(1,0,1,False),(1,0,1,True),(1,1,16,False)):
        if mode==3:
            picture=rgba if channels==4 else rgb
            planes=[layer.tobytes() for layer in picture.split()]
            planes.extend([b'\x43'*(w*h)]*(channels-len(planes)))
            width=w
        elif mode==0:
            planes=[b'\x19\x4d'*h]
            width=(w+7)//8
            picture=Image.frombytes('1',(w,h),planes[0])
        elif depth==16:
            raw=[n*795%65536 for n in range(w*h)]
            planes=[struct.pack('>'+'H'*len(raw),*raw)]
            picture=Image.new('L',(w,h))
            picture.putdata([(n*255+32767)//65535 for n in raw])
            width=w*2
        else:
            planes=[gray.tobytes()]
            picture=gray
            width=w
        head=psd_header(w,h,channels,mode,depth)
        wire=psd_data(head,planes,width,h,packed)
        emit('PSD','merged.psd',wire,picture,f'合并图 {mode}、{channels} 通道、{depth} 位，'+('PackBits' if packed else '原样'))
        if mode==0 or depth==16:
            cases[-1]['referenceMode']='source-layout'
            cases[-1]['referenceNote']=('原版一位图缓冲异常，Pillow 复读构造的 PSD 并核对实际黑白像素。' if mode==0 else
                '原版 16 位灰度的像素与大端样本不一致，按 Adobe 像素布局并用独立 16 位灰度读出核对。')

    # The highest-resolution tile grid has one clipped edge and a transparent missing tile.
    first=tile_pattern(256,112,15)
    second=tile_pattern(67,118,64)
    third=tile_pattern(79,27,81)
    spec=b'DZI\r\n333,300\r\n2\r\n2,2\r\nwest,east\r\n,south\r\n1,1\r\nunreferenced\r\n'
    # Right crop is the declared 333-pixel width as the last tile is clipped.
    predict=Image.new('RGBA',(333,283))
    predict.paste(first,(0,0))
    predict.paste(second,(256,0))
    predict.paste(third.crop((0,0,77,27)),(256,256))
    raw0=encode(first,'PNG')
    raw1=encode(second,'PNG')
    raw2=encode(third,'PNG')
    emit('DZI','canvas.dzi',spec,predict,'连续图块、留白、剪裁边缘及跳过缩略层',
         {'tex/west.png':raw0,'tex/east.png':raw1,'tex/south.png':raw2},nested=False)
    first=tile_pattern(120,65,216)
    spec=b'DZI\r\n256,256\r\n1\r\n1,1\r\ncontained\r\n'
    stamp=encode(first,'PNG')
    emit('DZI','panel.dzi',spec,first,'裁剪真实尺寸和 MGF 图块',
         {'tex/contained.mgf':b'MalieGF\0'+stamp[8:]},nested=False)

    a=tile_pattern(16,16,37)
    b=tile_pattern(16,16,84)
    for version in (1,2):
        size=(14,12)
        scenario=[(0,1,0,0.25,0.50,8 if version==1 else 5,8 if version==1 else 6),
                  (1,9,6,0,0.25,8,8 if version==1 else 7)]
        canvas=Image.new('RGBA',size)
        for label,x,y,u,v,dim_w,dim_h in scenario:
            tile=[a,b][label]
            sx,sy=int(u*tile.width),int(v*tile.height)
            dim_w=min(size[0]-x,dim_w)
            dim_h=min(size[1]-y,dim_h)
            canvas.paste(tile.crop((sx,sy,sx+dim_w,sy+dim_h)),(x,y))
        names=['.\\base.png','items.png']
        raw=dpo_header(version,size,names,scenario,8)
        emit('DPO','tiles.dpo',raw,canvas,f'分块版本 {version}、源图定位和边界裁剪',
             {'base.png':encode(a,'PNG'),'items.png':encode(b,'PNG')},nested=False)

    folder=root/'混合封包'
    folder.mkdir(exist_ok=True)
    with zipfile.ZipFile(folder/'layers.zip','w',zipfile.ZIP_DEFLATED) as out:
        for case in cases:
            if case['nested']:
                p=root/case['source']
                out.write(p,case['id']+'/'+p.name)
    neg=root/'反例'
    neg.mkdir(exist_ok=True)
    tex=neg/'tex'
    tex.mkdir(exist_ok=True)
    (neg/'missing.dzi').write_bytes(b'DZI\r\n320,120\r\n1\r\n2,1\r\nabsent,absent2\r\n')
    (neg/'missing.psd').write_bytes(psd_header(16,16,3,3,8)+b'\0\x02')
    dump(root/'图片样本.json',cases)


def reference(root):
    cases=read(root/'图片样本.json')
    original=read(root/'原版像素对照.json')
    dump(root/'本机原版像素明细.json',original)
    rows={r['id']:r for r in original}
    for case in cases:
        if case.get('referenceMode')!='source-layout':continue
        p=root/case['source']
        if case['id']=='case008':
            data=p.read_bytes()
            version,n,h,w,depth,mode=struct.unpack_from('>H6xHIIHH',data,4)
            assert (version,n,depth,mode)==(1,1,16,1)
            at=26
            for idx in range(3):at+=struct.unpack_from('>I',data,at)[0]+4
            assert data[at:at+2]==b'\0\0'
            source=Image.frombytes('I;16B',(w,h),data[at+2:])
            im=Image.new('L',(w,h))
            im.putdata([round(value/257) for value in source.get_flattened_data()])
        else:
            im=Image.open(p)
        im=im.convert('RGBA')
        digest=hashlib.sha256(im.tobytes()).hexdigest()
        assert digest==case['expectedPixels'],case['id']
        actual=dict(w=im.width,h=im.height,bgra=hashlib.sha256(im.tobytes('raw','BGRA')).hexdigest())
        note=rows[case['id']]
        assert note.get('error') or note['decoded']!=note['expected'],note
        rows[case['id']]=dict(id=case['id'],owner=case['owner'],decoded=actual,expected=actual,
                              referenceMode=case['referenceMode'])
    dump(root/'原版像素对照.json',list(rows.values()))


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':create(root)
    elif sys.argv[1]=='reference':reference(root)
    else:verify(root,Path(sys.argv[3]),sys.argv[4:])
