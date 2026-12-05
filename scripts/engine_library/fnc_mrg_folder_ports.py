"""Exercise F&C MRG, Overture MRG and independently recovered MCA frames."""
from pathlib import Path
import hashlib
import struct
import sys

from PIL import Image

from fairytale_and_aqua_folder_ports import lzss, make_voice
from legacy_archive_folder_ports import verify
from unity_companion_folder_ports import img
from verify_audio_folder_ports import dump, lines, read, run

mask32=(1<<32)-1
def params(freq):
 total=sum(freq)
 cum=[sum(freq[:i]) for i in range(256)]
 scale=65536//total
 mask=(1<<(8+((total-1)>>8).bit_length()))-1
 return cum,scale,mask
def enc(raw,freq):
 cum,scale,mask=params(freq)
 low=0;ran=mask32;out=bytearray()
 def shift():
  nonlocal low
  out.append(low>>24);low=(low<<8)&mask32
 for v in raw:
  width=(((ran>>8)*scale)&mask32)>>8
  assert width>0
  low=(low+cum[v]*width)&mask32
  ran=freq[v]*width
  while (((low+ran)&mask32)^low)&0xff000000==0:
   shift();ran=(ran<<8)&mask32
  while ran<=mask:
   ran=((~low&mask)<<8)&mask32
   shift()
 for i in range(4):shift()
 return out

def u32(*v):
    return struct.pack('<'+'I'*len(v),*v)


def sha(data):
    return hashlib.sha256(data).hexdigest()


def fname_code(label):
    h=ord(label[0].upper())
    for c in label:
        if c!='.':h=((h<<6)+h+ord(c.upper()))&0xffffffff
    return h


def mrg2mask(data,state,key):
    table=bytearray()
    for i in range(256):
        alt=((state<<16)|(state>>16))&0xffffffff
        state,key=(state+key+alt)&0xffffffff,state
        table.append(state&255)
    return bytes(x^table[i&255] for i,x in enumerate(data))


def rotate_mask(data,seed):
    n=len(data)
    out=bytearray()
    for i,c in enumerate(data):
        v=c^seed
        out.append((v>>1)|(v<<7&255))
        seed=(seed+n-i)&255
    return out


def fc_lzss(data):
    body=bytearray(lzss(data))
    i=0
    while i<len(body):
        control=body[i];i+=1
        for shift in range(8):
            if i==len(body):break
            if control&(1<<shift):i+=1
            else:
                v=body[i+1];body[i+1]=(v>>4)|(v<<4&255)
                i+=2
    return body


def fc_arith(data,weighted):
    freq=[1+(i%9 if weighted else 0) for i in range(256)]
    coded=enc(data,freq)
    return u32(len(data)^int.from_bytes(coded[:4],'little'))+bytes(freq)+coded


def mrg_pack(items,key,version,leaf,weighted):
    overture=version>=2
    width,pointer=(87,79) if overture else (32,28)
    dirsize=width*(len(items)+1)
    start=16+dirsize
    table=bytearray(dirsize);contents=bytearray()
    scheme=fname_code(leaf)
    for i,(name,value,method) in enumerate(items):
        at=i*width
        label=name.encode('cp932')
        table[at:at+len(label)]=label
        struct.pack_into('<I',table,at+(65 if overture else 14),len(value))
        table[at+(69 if overture else 18)]=method
        struct.pack_into('<I',table,at+pointer,start+len(contents))
        if method==0:
            if overture:value=mrg2mask(value,fname_code(name),scheme)
        elif method==1:
            value=fc_lzss(value)
        elif method in (2,3):
            if method==(3 if overture else 2):value=fc_lzss(value)
            value=fc_arith(value,weighted)
        contents+=value
    struct.pack_into('<I',table,dirsize-width+pointer,start+len(contents))
    if overture:table=mrg2mask(table,scheme,0x285ee76f)
    else:table=rotate_mask(table,key)
    return b'MRG\0'+struct.pack('<HHII',int(bool(version)),version,start,len(items))+table+contents


def sample_raster(depth,w,h,seed):
    im=Image.new('RGB',(w,h))
    if depth==8:
        pal=[((i*11)%256,(i*17)%256,(i*23)%256) for i in range(256)]
        indices=bytes(((x//7)*51+(y//6)*63+seed)%256 for y in range(h) for x in range(w))
        im.putdata([pal[x] for x in indices])
        raw=indices
        palette=bytes(x for r,g,b in pal for x in (b,g,r,0))
    else:
        im.putdata([((x//6*99+y//7*23+seed)%256,(x//7*53+22)%256,(x//4*94+y//8*31)%256) for y in range(h) for x in range(w)])
        raw=im.tobytes('raw','BGR')
        palette=b''
    stride=w*(depth//8)
    data=b''.join(raw[y:y+stride]+bytes((-stride)%4) for y in range(0,len(raw),stride))
    return im,palette,data


def mca_pack(depth,frames,seed):
    header=bytearray(36)
    header[:4]=b'MCA '
    struct.pack_into('<II',header,16,len(header),depth)
    struct.pack_into('<I',header,32,len(frames))
    tint=frames[0][1]
    index=bytearray();body=bytearray();raw_frames=[]
    for im,_,raw,compress in frames:
        encoded=rotate_mask(fc_lzss(raw) if compress else raw,seed)
        view=u32(int(compress),0,0,*im.size,len(encoded),len(raw),0)+encoded
        index+=u32(len(header)+len(tint)+4*len(frames)+len(body))
        body+=view
        raw_frames.append(view)
    return header+tint+index+body,raw_frames


def create(root):
    root.mkdir(exist_ok=True,parents=True)
    owners=read(root.parent/'封包第五十五批类型.json')
    cases=[]
    def emit(tag,leaf,data,rows,variant,key=None):
        id=f'case{len(cases)+1:03d}'
        path=root/'构造输入'/id/leaf
        path.parent.mkdir(parents=True,exist_ok=True)
        path.write_bytes(data)
        cases.append(dict(id=id,source=id+'/'+leaf,tag=tag,owner=owners[tag],rows=rows,
                          sample='构造文件',variant=variant,referenceByte=key))
    wav=make_voice()
    png=img('PNG',(193,44,120))
    info=b'[Colours]\ncount=256\n'+b'M'*900
    files=[('voice.wav',wav,0),('clear.png',png,1),('view.png',png,2),('colors.ini',info,3)]
    for version,seed in ((0,0),(1,251),(2,0),(4,0)):
        leaf=('picture.mrg' if version!=4 else 'SampleArc.mrg')
        inputs=mrg_pack(files,seed,version,leaf,version%2!=0 or version==4)
        expect=[dict(name=n,sha256=sha(body).upper(),category=cat)
                for (n,body,_),cat in zip(files,('语音','其他图像','其他图像','脚本与配置'))]
        emit('MRG' if version<2 else 'MRG/2',leaf,inputs,expect,f'{version} 版目录与四种载荷编码，压缩顺序核对')

    for depth,key in ((8,0),(24,137)):
        frames=[(*sample_raster(depth,w,h,s),flag) for w,h,s,flag in ((33,21,7,True),(13,14,23,True),(15,12,95,False))]
        wire,frames_raw=mca_pack(depth,frames,key)
        entries=[]
        for i,((image,_,_,_),raw) in enumerate(zip(frames,frames_raw)):
            image=image.convert('RGBA')
            entries.append(dict(name=f'animation#{i:04d}',category='其他图像',referenceSha256=sha(raw).upper(),
                                expectedRefPixels=sha(image.tobytes('raw','BGRA')),expectedPixels=sha(image.tobytes()),
                                geometry=[0,0,*image.size],previewOwner='GameRes|GameRes.PngFormat'))
        emit('MCA','animation.mca',wire,entries,f'{depth} 位色，压缩帧结构确定唯一参数后转出原样帧',key)

    partial=root/'坏压缩'
    partial.mkdir(exist_ok=True)
    (partial/'bad.mrg').write_bytes(mrg_pack([('voice.wav',wav,0),('untagged.raw',b'abc',4)],44,0,'bad.mrg',False))
    undecided=root/'仅原样MCA'
    undecided.mkdir(exist_ok=True)
    (undecided/'frames.mca').write_bytes(mca_pack(8,[(*sample_raster(8,29,22,13),False)],177)[0])
    dump(root/'构造样本期望.json',cases)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':create(root)
    else:
        out=Path(sys.argv[3]);cli=sys.argv[4:]
        result=verify(root,out,cli,sys.argv[1]=='recheck')
        if not result:
            dest=out/'坏压缩'
            run(*cli,'--extract',root/'坏压缩','--output',dest,'--rules-only','--no-compose')
            assert read(dest/'运行结果.json')['unexportedEntries']==1
            asset,=lines(dest/'assets.jsonl')
            assert asset['kind']=='audio'
            report=out/'MCA无充分证据.json'
            run(*cli,'--scan',root/'仅原样MCA','--report',report,'--rules-only')
            checked=[x for x in read(report)['readerTrials'] if 'McaOpener' in x['reader']]
            assert checked and all(x['reason']=='directory-invalid' for x in checked)
        raise SystemExit(result)
