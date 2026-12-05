"""Native folder acceptance for Zyx BDF, Ikura GAN and PVNS PBZ."""
from pathlib import Path
import base64
import hashlib
import struct
import sys

from PIL import Image

from fairytale_and_aqua_folder_ports import make_voice
from legacy_archive_folder_ports import verify
from unity_companion_folder_ports import img
from verify_audio_folder_ports import dump, lines, read, run


def u32(*values):
    return struct.pack('<'+'I'*len(values),*values)


def hash_of(b):
    return hashlib.sha256(b).hexdigest()


def bgr(colors):
    return bytes(c for rgb in colors for c in rgb[::-1])


def bdf_key(total,seed):
    colors=[(29+seed,43,180),(230,55,91),(64,98,seed),(143,26,32)]
    encoded=bytearray(bytes((8,))+bgr(colors))
    for op,n,distance in ((1,4,4),(3,1,4),(4,1,8),(2,2,9),(0,3,1)):
        encoded.append(op)
        if op in (0,1,2):encoded.append(n)
        if op in (1,3):encoded.append(distance)
        if op in (2,4):encoded.extend(struct.pack('<H',distance))
        for i in range(n):colors.append(colors[-distance])
    while len(colors)<total:
        count=min(total-len(colors),255)
        encoded.extend((0,count))
        colors.extend([colors[-1]]*count)
    return bytes(encoded),colors


def bdf_delta(previous,seed):
    colors=previous.copy()
    body=bytearray()
    position=0
    for skip,changes in ((8,[(231,9,seed),(120,30,24)]),(270,[(210,seed,21)]),(77,[(170,23,110),(27,39,seed)])):
        if skip<256:body.extend((5,skip))
        else:body.extend(bytes([6])+struct.pack('<H',skip))
        position+=skip
        body.append(6+len(changes))
        body.extend(bgr(changes))
        colors[position:position+len(changes)]=changes
        position+=len(changes)
    return bytes(body),colors


def bdf_pack(w,h,frames):
    table=bytearray();data=bytearray()
    for delta,encoded in frames:
        table.extend(u32(len(data),len(encoded),int(delta),0,0,w,h))
        data.extend(encoded)
    return u32(len(frames))+table+data


def gan_num(value):
    if value<0x80:return bytes([value])
    if value<0x7fff:return (0x8000|value).to_bytes(2,'big')
    return b'\xff\xff'+u32(value)


def gan_colors(colors):
    blobs=[];start=0
    while start<len(colors):
        value=colors[start];end=start+1
        while end<len(colors) and colors[end]==value:end+=1
        blobs.append(bgr([value]))
        if end-start>=2:blobs.extend((bgr([value]),gan_num(end-start)))
        start=end
    return b''.join(blobs)


def gan_delta(old,patches):
    pic=old.copy();position=0
    control=bytearray();colors=[]
    for start,pixels in patches:
        control+=b'\x00'+gan_num(start-position)+gan_num(len(pixels))+b'\x00'
        colors.extend(pixels)
        pic[start:start+len(pixels)]=pixels
        position=start+len(pixels)
    return u32(4+len(control))+control+gan_colors(colors),pic


def gan_pack(frames):
    start=0x2010+16*len(frames)
    pad=bytearray(0x2010)
    pad[:8]=b'GANM0100'
    struct.pack_into('<I',pad,12,len(frames))
    index=bytearray();body=bytearray()
    for id,parent,data in frames:
        index+=u32(id,parent,start+len(body),len(data))
        body+=data
    return pad+index+body


def pbz_mask(data,key):
    return bytes((v^128)^key[i%len(key)] for i,v in enumerate(data))


def pvns_script(script,key):
    args=[(0,bytes([v^126])) for v in script[:script.index(b'MMM')+1]]
    rest=len(script)-len(args)
    assert 3<=rest<=34
    args.append((1,struct.pack('<H',rest-3)))
    flags=bytearray((len(args)+7)//8)
    for i,(take,_) in enumerate(args):
        flags[i//8]|=take<<(7-i%8)
    transformed=flags+b''.join(data for _,data in args)
    encoded=bytearray(((b-53)&255)^key[i%len(key)] for i,b in enumerate(transformed))
    for i in range(0,len(encoded)-1,2):encoded[i],encoded[i+1]=encoded[i+1],encoded[i]
    encoded=bytearray(((c<<3)|(c>>5))&255 for c in encoded)
    fields=u32(sum(encoded),len(flags),0,len(script))
    fields=bytes(((b+16)&255)^245 for b in fields)
    keymask=0x817543
    for i in range(0,len(encoded)-3,4):
        word=struct.unpack_from('<I',encoded,i)[0]
        struct.pack_into('<I',encoded,i,word^keymask)
        keymask=(keymask+0x1352467)&0xffffffff
    return b'PSRA'+fields+encoded


def pbz_pack(items,key):
    directory=bytearray();segments=bytearray()
    for name,data in items:
        label=name.encode('cp932')+b'\0'
        directory+=u32(24+len(label),len(data),len(segments),0,0,0)+label
        segments+=pbz_mask(data,key)
    return b'PBZ1'+u32(len(items),len(directory),0)+pbz_mask(directory,key)+segments


def create(root,profile):
    root.mkdir(exist_ok=True,parents=True)
    owners=read(root.parent/'封包第五十四批类型.json')
    cases=[]
    def emit(tag,leaf,data,rows,variant):
        id=f'case{len(cases)+1:03d}'
        path=root/'构造输入'/id/leaf
        path.parent.mkdir(exist_ok=True,parents=True)
        path.write_bytes(data)
        cases.append(dict(id=id,source=id+'/'+leaf,tag=tag,owner=owners[tag],rows=rows,
                          sample='构造文件',variant=variant))

    def expected_frame(name,wire,colors,w,h):
        rgba=bytes(v for rgb in colors for v in rgb+(255,))
        bgra=bytes(v for rgb in colors for v in rgb[::-1]+(255,))
        return dict(name=name,category='其他图像',previewOwner='GameRes|GameRes.PngFormat',
                    expectedPixels=hash_of(rgba),expectedRefPixels=hash_of(bgra),referenceSha256=hash_of(wire).upper(),
                    geometry=[0,0,w,h])

    w,h=40,10
    for reset in (False,True):
        raw,before=bdf_key(w*h,30)
        wire1,frame1=bdf_delta(before,47)
        changed,frame2=bdf_key(w*h,70) if reset else bdf_delta(frame1,55)
        wire3,frame3=bdf_delta(frame2,84)
        frames=[(False,raw,before),(True,wire1,frame1),(not reset,changed,frame2),(True,wire3,frame3)]
        emit('BDF','slice.bdf',bdf_pack(w,h,[(delta,blob) for delta,blob,_ in frames]),
             [expected_frame(f'slice#{i:02d}',blob,colors,w,h) for i,(_,blob,colors) in enumerate(frames)],
             '首帧、两种距离、短长跳过，并核对更新链'+('和关键帧重置' if reset else ''))

    w,h=800,600
    base=[(31,122,170)]*140000+[(95,200,15)]*218000+[(7,42,69)]*122000
    key=gan_colors(base)
    wire_d,d=gan_delta(base,[(5,[(1,7,15)]*5),(710,[(12,74,189)]*155),(203100,[(19,30,72)])])
    wire_e,e=gan_delta(d,[(318,[(42,126,231)]*4),(310000,[(63,187,91)]*500)])
    wire_f,f=gan_delta(base,[(72,[(123,45,67)]*153),(400000,[(63,85,209)]*230)])
    frames=[(100,0,key,base),(102,101,wire_e,e),(101,100,wire_d,d),(103,100,wire_f,f)]
    emit('GAN','motion.gan',gan_pack([(i,r,raw) for i,r,raw,_ in frames]),
         [expected_frame(f'motion#{i:02d}',raw,colors,w,h) for i,(_,_,raw,colors) in enumerate(frames)],
         '800×600 基底、三个数字长度、前向与共享引用和连续颜色')

    keys=read(profile)
    akey,skey=(base64.b64decode(keys[field]) for field in ('archive','script'))
    png=img('PNG',(12,184,59));wav=make_voice();clear=b'[Game]\nName='
    for qt in (19,33):
        script=clear+b'M'*qt
        pscript=pvns_script(script,skey)
        raw=[('voice/play.wav',wav),('scene.png',png),('scn.scr',pscript),('settings.ini',clear)]
        exp=[('voice/play.wav',wav,'语音'),('scene.png',png,'其他图像'),
             ('scn.scr',script,'脚本与配置'),('settings.ini',clear,'脚本与配置')]
        emit('PBZ','data.pbz',pbz_pack(raw,akey),
             [dict(name=n,sha256=hash_of(b).upper(),category=c) for n,b,c in exp],
             '登记方案、索引和载荷掩码、PSRA 校验和、字节旋转、字典回引')

    bad=root/'风险反例'
    bad.mkdir(exist_ok=True)
    broken=bytearray(pvns_script(clear+b'M'*19,skey));broken[-1]^=1
    (bad/'demo.pbz').write_bytes(pbz_pack([('voice/ok.wav',wav),('broken.scr',broken)],akey))
    (bad/'cycle.gan').write_bytes(gan_pack([(10,9,wire_d),(9,10,wire_e),(11,0,key)]))
    dump(root/'构造样本期望.json',cases)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':create(root,Path(sys.argv[3]))
    else:
        out=Path(sys.argv[3]);cmd=sys.argv[4:]
        run_result=verify(root,out,cmd,sys.argv[1]=='recheck')
        if not run_result:
            dst=out/'风险反例'
            run(*cmd,'--extract',root/'风险反例','--output',dst,'--rules-only','--no-compose')
            assert read(dst/'运行结果.json')['unexportedEntries']==3
            counts=sorted(a['kind'] for a in lines(dst/'assets.jsonl'))
            assert counts==['audio','image']
        raise SystemExit(run_result)
