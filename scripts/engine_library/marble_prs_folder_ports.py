"""Verify Marble PRS backreferences, alpha and horizontal predictor."""
from pathlib import Path
import hashlib
import struct
import sys
import zipfile

from PIL import Image

from picture_folder_ports import verify
from verify_audio_folder_ports import dump, read


def packets(commands):
    out=[]
    for i in range(0,len(commands),8):
        group=commands[i:i+8]
        out.append(bytes([sum(flag<<(7-n) for n,(flag,_) in enumerate(group))]))
        out.extend(data for flag,data in group)
    return b''.join(out)


def create(root):
    root.mkdir(exist_ok=True,parents=True)
    owner=read(root.parent/'图像第三十一批类型.json')['PRS']
    cases=[]
    def emit(w,h,depth,flag,commands,result,label):
        if flag&128:
            raw=bytearray(result)
            for i in range(depth,len(raw)):
                raw[i]=(raw[i]+raw[i-depth])&255
            result=raw
        assert len(result)==w*h*depth
        mode='RGB' if depth==3 else 'RGBA'
        picture=Image.frombytes(mode,(w,h),bytes(result),'raw','BGR' if depth==3 else 'BGRA').convert('RGBA')
        if depth==4 and len(set(result[3::4]))==1:
            picture.putalpha(255)
        key='case'+str(len(cases)+1).zfill(3)
        source=Path('文件夹')/key/'layer.prs'
        (root/source.parent).mkdir(exist_ok=True,parents=True)
        compressed=packets(commands)
        wire=struct.pack('<2sBBIIHH',b'YB',flag,depth,len(compressed),0,w,h)+compressed
        (root/source).write_bytes(wire)
        expect=Path('凭据')/(key+'.png')
        (root/expect.parent).mkdir(exist_ok=True)
        picture.save(root/expect)
        cases.append(dict(id=key,tag='PRS',owner=owner,source=source.as_posix(),selected=source.parent.as_posix(),
                          canonical=expect.as_posix(),canonicalOwner='GameRes|GameRes.PngFormat',
                          sample='构造文件',sourceSha256=hashlib.sha256(wire).hexdigest(),variant=label,
                          expectedPixels=hashlib.sha256(picture.tobytes()).hexdigest(),width=w,height=h,entries=1))

    def literals(data):
        return [(0,bytes([b])) for b in data]

    source=bytes((53*n)%256 for n in range(60))
    emit(5,4,3,0,literals(source),source,'24 位逐字节')
    source=bytes((71*n)%256 for n in range(64))
    emit(4,4,4,128,literals(source),source,'32 位按相邻像素的通道累加，含 Alpha')
    source=bytes(x for n in range(20) for x in (n,5*n,3*n,41))
    emit(5,4,4,0,literals(source),source,'32 位固定 Alpha 的不透明识别')
    source=bytes(range(12))+bytes(range(12,42))
    commands=[(1,bytes([((12-9)<<2)|3])+source[:12]),(1,bytes([((30-9)<<2)|3])+source[12:])]
    emit(7,2,3,0,commands,source,'两个长度的字面量段')

    simple=b'\x19\x26\x3b'
    chosen=bytearray(simple)
    commands=literals(simple)
    for distance,length in ((1,2),(3,3),(4,4)):
        v=((distance-1)<<2)|(length-2)
        commands.append((1,bytes([v])))
        for _ in range(length):chosen.append(chosen[-distance])
    for distance,length in ((5,11),(19,14)):
        # Keep the first long distance inside the actual history for the chosen pattern.
        assert distance<=len(chosen)
        word=((distance-1)<<4)|(length-3)
        commands.append((1,bytes([0x80|(word>>8),word&255])))
        for _ in range(length):chosen.append(chosen[-distance])
    pad=(-len(chosen))%3
    commands+=literals(bytes(pad))
    chosen+=bytes(pad)
    emit(len(chosen)//3,1,3,0,commands,chosen,'三种短回引与两个普通长回引')

    for code,n in [(22,25),(254,1024),(255,4096)]:
        start=bytes((255+i)%256 for i in range(21))
        choice=start+bytes([start[-1]])*n
        pad=(-len(choice))%3
        emit((len(choice)+pad)//3,1,3,0,
             literals(start)+[(1,bytes([0xc0,0,code]))]+literals(bytes(pad)),choice+bytes(pad),
             '扩展长度参数 '+str(code))

    nested=root/'混合封包'
    nested.mkdir(exist_ok=True)
    with zipfile.ZipFile(nested/'layers.zip','w',zipfile.ZIP_DEFLATED) as z:
        for row in cases:
            f=root/row['source']
            z.write(f,row['id']+'/'+f.name)
    bad=root/'反例'
    bad.mkdir(exist_ok=True)
    (bad/'empty.prs').write_bytes(struct.pack('<2sBBIIHH',b'YB',0,3,4,0,8,8)+b'\x80\xff\x00\xff')
    dump(root/'图片样本.json',cases)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':create(root)
    else:verify(root,Path(sys.argv[3]),sys.argv[4:])
