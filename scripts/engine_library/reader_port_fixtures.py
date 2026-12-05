"""Independent binary fixtures for the BlueBox archive reader route. No game or GARbro DLL is used to construct inputs."""
from pathlib import Path
from io import BytesIO
from hashlib import sha256,sha1
from zipfile import ZipFile,ZIP_STORED,ZIP_DEFLATED
import json,struct,sys

def create(root):
    root=Path(root)
    good=root/'构造输入';bad=root/'反例输入'
    for p in (good,bad):p.mkdir(parents=True,exist_ok=True)
    manifest=[]
    contents=[b'first payload\x00\xff\x83\x65', bytes(range(1,107))]
    names=['a.bin','日文.txt']
    def emit(tag,blob,rows,ext='.pak'):
        filename=f'case{len(manifest):03}{ext}'
        (good/filename).write_bytes(blob)
        (bad/filename).write_bytes(blob[:min(13,len(blob)//2)])
        manifest.append(dict(tag=tag,source=filename,rows=[dict(name=n,sha256=sha256(b).hexdigest().upper()) for n,b in rows]))
    def word(buf,at,val,width=4):buf[at:at+width]=int(val).to_bytes(width,'little')
    def fill(buf,at,s,size,enc='cp932'):
        raw=s.encode(enc)
        assert len(raw)<size
        buf[at:at+len(raw)]=raw
    # Each fixture below declares its own on-disk layout; the reader profile is never consulted.
    def table(tag,magic,count_field,start,width,n_at,n_size,pos_at,size_at,*,count_width=4,table_ptr=None,base_ptr=None,relative=False,minimum_ptr=None,
              end_record=False,whole_size=None,ext_field=None,wide=False,blank=False,file_ext=".pak",gap=7,plain_length=None):
        n=2+int(blank)+int(end_record);first=start+width*n+gap
        data=bytearray(first);data[:len(magic)]=magic;word(data,count_field,n,count_width)
        if table_ptr is not None:word(data,table_ptr,start)
        if base_ptr is not None:word(data,base_ptr,first)
        if minimum_ptr is not None:word(data,minimum_ptr,first)
        effective=[]
        for i,(name,body) in enumerate(zip(names,contents)):
            pos=start+width*(i+(1 if blank and i else 0)); dest=name
            if wide:fill(data,pos,'folder',128,'utf-16le');dest='folder/'+name
            fill(data,pos+n_at,Path(name).stem if ext_field is not None else name,n_size,'utf-16le' if wide else 'cp932')
            if ext_field is not None:fill(data,pos+ext_field,Path(name).suffix[1:],4)
            adjust=(start+n*width if relative else first if base_ptr is not None else 0)
            word(data,pos+pos_at,len(data)-adjust)
            if size_at>=0:word(data,pos+size_at,len(body))
            if plain_length is not None:word(data,pos+plain_length,len(body))
            data.extend(body);effective.append((dest,body))
        if end_record:word(data,start+(n-1)*width+pos_at,len(data))
        if whole_size is not None:word(data,whole_size,len(data))
        emit(tag,data,effective,file_ext)
    table('FPK/MFWY',b'MFWY',4,16,32,0,24,28,24,minimum_ptr=8)
    table('MIF',b'MIF\0',4,8,24,0,16,16,20)
    table('ARC/ARC1',b'ARC1',4,48,24,0,16,20,16,table_ptr=8)
    table('ARC/ApplePie',b'ARC\x10',4,36,24,0,16,20,16,table_ptr=12)
    table('CPA',b'CPA\0',12,32,32,0,16,16,20,base_ptr=8,blank=True)
    table('PHS',b'KPHS',12,80,20,0,12,12,16,relative=True)
    table('DPF',b'DPFL',4,6,24,0,16,16,20,count_width=2)
    table('DAT/MUSE',b'MUSE',16,22,267,11,256,7,2,count_width=2)
    table('NAF',b'1.BROWNIE',48,96,32,0,16,20,24,table_ptr=52,ext_field=16)
    table('K5',b'K5\x01\0',4,64,256,128,64,200,204,table_ptr=8,wide=True)
    table('DAT/CLS',b'CLS_FILELINK',16,48,64,0,40,44,48,table_ptr=24)
    table('PK/BISHOP',bytes.fromhex('8C8E504B'),4,12,560,0,512,516,520)
    table('TEX/LEAF',b'TEX PACK0.02',12,32,40,0,32,32,36,relative=True)
    table('ARC0/WILL',b'ARC0',8,16,32,12,20,0,4,whole_size=4)
    table('DAT/FPACK',b'FPACK\0',6,16,24,0,16,16,20,count_width=2,whole_size=8)
    table('MFG',b'ALPF',4,8,20,0,16,16,-1)
    table('WVX',b'WVX0',8,16,32,0,28,28,-1,whole_size=4)
    table('UCG',b'\x64\0\0\0',4,8,24,0,20,20,-1)
    table('ADPACK32',b'ADPACK32',12,16,32,0,24,28,-1,end_record=True)
    # CRI stores names after the last sector-aligned payload.
    afs=bytearray(0x800*3+96);afs[:4]=b'AFS\0';word(afs,4,2)
    for i,(n,b) in enumerate(zip(names,contents)):
        at=0x800*(i+1);struct.pack_into('<II',afs,8+8*i,at,len(b));afs[at:at+len(b)]=b
        fill(afs,0x1800+i*48,n,32)
    emit('AFS',afs,zip(names,contents),'.afs')
    for version in (1,2):
        yks=bytearray(36);yks[:8]=b'YKS001\x01\0';word(yks,32,36);yks+=bytes(v^0xaa for v in contents[1])
        clear=bytearray(yks[:36]);clear[6]=0;clear+=contents[1]
        ykc=bytearray(24);ykc[:8]=f'YKC00{version}'.encode()+b'\0\0';pairs=[]
        for n,b in zip(['a.bin','章/abc.yks'],[contents[0],yks]):
            at=len(ykc);ykc+=b;name_pos=len(ykc);name=n.encode('cp932' if version==1 else 'utf8')+b'\0';ykc+=name
            pairs.append(struct.pack('<IIIII',name_pos,len(name),at,len(b),0))
        word(ykc,16,len(ykc));word(ykc,20,40);ykc+=b''.join(pairs)
        emit('YKC',ykc,[('a.bin',contents[0]),('章/abc.yks',clear)],'.ykc')
    for version in (2,6,8):
        # Use ASCII to be independent of the machine's configured PFS name code page.
        pn=['res/a.bin','res/b.txt'];h=[x.encode() for x in pn];extra=12 if version==2 else 4
        index=bytearray((b'\0'*4 if version==2 else b'')+struct.pack('<I',2))
        start=7+len(index)+sum(len(x)+4+extra+8 for x in h)
        for n,b in zip(h,contents):
            index+=struct.pack('<I',len(n))+n+bytes(extra)+struct.pack('<II',start,len(b));start+=len(b)
        key=sha1(index).digest();body=b''.join(bytes(c^key[i%20] for i,c in enumerate(b)) if version==8 else b for b in contents)
        emit('PFS',f'pf{version}'.encode()+struct.pack('<I',len(index))+index+body,zip(pn,contents),'.pfs')
    mpk=bytearray(8);idx=bytearray(80)
    for i,(n,b) in enumerate(zip(['a.bin','code.msc'],[contents[0],b'\0'+contents[1]])):
        fill(idx,i*40,n,32);struct.pack_into('<II',idx,i*40+32,len(mpk),len(b))
        mpk+=b if i==0 else bytes(x^0x88 for x in b)
    word(mpk,0,len(mpk));word(mpk,4,2);mpk+=bytes(v^0xa7 for v in idx)
    emit('MPK',mpk,[('a.bin',contents[0]),('code.msc',b'\0'+contents[1])],'.mpk')
    stream=BytesIO()
    with ZipFile(stream,'w') as archive:
        for i,(name,body) in enumerate(zip(['folder/a.bin','章/二.txt'],contents)):archive.writestr(name,body,compress_type=[ZIP_STORED,ZIP_DEFLATED][i])
    emit('ZIP',stream.getvalue(),zip(['folder/a.bin','章/二.txt'],contents),'.zip')
    def auto(tag,head,make_payload,suffix=''):
        stem=f'case{len(manifest):03}'
        emit(tag,head,[(f'{stem}#{i:04d}'+suffix,b) for i,b in enumerate(make_payload)])
    alk=bytearray(b'ALK0'+struct.pack('<I',2)+bytes(16))
    for i,b in enumerate(contents):struct.pack_into('<II',alk,8+8*i,len(alk),len(b));alk+=b
    auto('ALK',alk,contents)
    auto('MJA',b'MJA0'+struct.pack('<I',2)+b''.join(struct.pack('<I',len(b))+b for b in contents),contents)
    auto('MGX',b'MGX\x1a'+struct.pack('<III',2,16,16+len(contents[0]))+b''.join(contents),contents,'.GRX')
    abelnames=b''.join(n.encode('cp932')+b'\0' for n in names)
    raw=bytearray(b'FPK\0'+struct.pack('<II',2,len(abelnames))+bytes(16)+abelnames)
    for i,b in enumerate(contents):struct.pack_into('<II',raw,12+8*i,len(raw),len(b));raw+=b
    emit('DAT/FPK',raw,zip(names,contents))
    for version in (100,110):
        namesize=sum(len(n.encode('cp932'))+1+(12 if version==110 else 8) for n in names)
        raw=bytearray(b'GLNK'+struct.pack('<HIII',version,2,18,namesize));body=b''
        for n,b in zip(names,contents):
            encoded=n.encode('cp932');raw+=bytes([len(encoded)])+encoded+struct.pack('<II',18+namesize+len(body),len(b))+bytes(4 if version==110 else 0);body+=b
        emit('GLNK/MIRIS',raw+body,zip(names,contents))
    raw=bytearray(b'mrg0'+struct.pack('<III',2,16+76*2,0)+bytes(76*2))
    for i,(n,b) in enumerate(zip(names,contents)):fill(raw,16+i*76,n,64);word(raw,16+i*76+64,len(b));raw+=b
    emit('MRG/mrg0',raw,zip(names,contents))
    raw=bytearray(16);raw[:6]=b'MYK00\x1a';word(raw,8,2,2);raw+=b''.join(contents);word(raw,10,len(raw))
    for n,b in zip(names,contents):
        row=bytearray(16);fill(row,0,n,12);word(row,12,len(b));raw+=row
    emit('DAT/CHERRY',raw,zip(names,contents))
    raw=bytearray(32);raw[:16]=b'BSS-Composition\0';raw[17]=2;expected=[]
    for i,b in enumerate(contents):
        image=bytearray(64);image[:3]=b'BSS';word(image,54,len(b));image+=b;raw+=image
        expected.append((f'case{len(manifest):03}#{i:03d}.bsg',image))
    emit('BSC',raw,expected)
    namefields=[n.encode('cp932') for n in names];start=14+sum(8+len(n) for n in namefields);raw=bytearray(b'SOUNDDATE '+struct.pack('<I',2));body=b''
    for n,b in zip(namefields,contents):raw+=struct.pack('<II',start+len(body),len(n))+n;body+=b
    emit('VBD/SOUND',raw+body,zip(names,contents))
    for v in (2,3):
        header=bytearray(32);header[:14]=b'ARCFORM'+str(v).encode()+b' WBUG '
        index=bytearray();body=b'';start=32+sum(20+len(n) for n in namefields)
        for n,b in zip(namefields,contents):
            row=bytearray(20);struct.pack_into('<II',row,0,start+len(body),len(b));row[9]=len(n);index+=row+n;body+=b
        struct.pack_into('<IIII',header,16,2,32,len(index),start);emit('WBP',header+index+body,zip(names,contents))
    import zlib
    frames=[bytes([3,4,5,255,9,8,7,6]),bytes([22,23,24,255,40,39,38,255])]
    h=bytearray(44);h[:4]=b'hzc1';struct.pack_into('<II',h,4,16,32);h[12:16]=b'NVSG';struct.pack_into('<HHHhh',h,18,1,2,1,-3,6);word(h,32,2)
    emit('HZC/MULTI',h+zlib.compress(b''.join(frames)),[(f'case{len(manifest):03}#{i:03}',b) for i,b in enumerate(frames)],'.hzc')

    table('DAT/UNA',b'UNA\x00001\x00',8,32,48,0,32,32,36)
    table('PAC/PARSLEY',b'PAC0',4,8,40,0,32,32,36)
    table('CAB/PackDat3',b'PackDat3',8,12,268,0,256,256,260,plain_length=264)
    table('MPK/MAGES',b'MPK\x00',8,72,256,24,224,0,8,plain_length=16,file_ext='.mpk')
    table('UK',b'UK',2,4,24,0,16,16,20,count_width=2)
    table('PKD/ZONE',bytes([1,0,0,0]),4,16,44,0,32,32,36,base_ptr=12,file_ext='.pkd')
    table('GSP',b'',0,4,64,8,56,0,4,gap=0,file_ext='.gsp')
    table('PFD',b'',0,4,32,0,21,24,28,ext_field=21,gap=0,file_ext='.pfd')
    table('BMX',b'',4,16,32,0,28,28,-1,whole_size=0,gap=0,file_ext='.bmx')
    table('PAC/CLIO',b'',0,4,40,0,32,36,32,gap=0,file_ext='.pac')
    table('PAK/ALPHA',b'',0,4,48,0,32,44,36,gap=0)
    table('PAK/REDZONE',b'',0,4,84,0,68,68,72,gap=0)
    raw=bytearray(b'GPK2'+bytes(4));raw+=b''.join(contents);word(raw,4,len(raw));raw+=struct.pack('<I',2);pos=8
    for n,b in zip(names,contents):
        row=bytearray(136);struct.pack_into('<II',row,0,pos,len(b));fill(row,8,n,128);raw+=row;pos+=len(b)
    emit('GPK2',raw,zip(names,contents))
    for tag in ['PAC/SHA','PAK/ACE']:
        is_sha=tag=='PAC/SHA';start=12 if is_sha else 8;width=80 if is_sha else 24
        raw=bytearray(start+2*width);raw[:4]=b'SHA_' if is_sha else b'PACK';word(raw,8 if is_sha else 4,2 if is_sha else 48)
        for i,(n,b) in enumerate(zip(names,contents)):
            at=start+i*width;encoded=n.encode('utf-8' if is_sha else 'cp932')
            k=at if is_sha else at+8;raw[k]=len(encoded);raw[k+1:k+1+len(encoded)]=encoded
            struct.pack_into('<II',raw,at+64 if is_sha else at,len(raw),len(b));raw+=b
        emit(tag,raw,zip(names,contents))
    raw=bytearray(0x20000);raw[0]=46;raw[64:66]=b'..'
    for i,(n,b) in enumerate(zip(names,contents)):
        at=128+i*64;fill(raw,at,n,48);word(raw,at+48,len(raw)-0x20000);word(raw,at+56,len(b));raw+=b
    emit('PAK/HERB',raw,zip(names,contents))
    raw=bytearray()
    for n,b in zip(names,contents):
        header=bytearray(266);fill(header,0,n,260);word(header,261,len(b));raw+=header+b
    emit('PACK/Irrlicht',raw,zip(names,contents),'.pack')
    raw=bytearray(48);ascii_names=['entry1.bin','entry2.arc']
    for i,(n,b) in enumerate(zip(ascii_names,contents)):fill(raw,16*i,n,12);word(raw,16*i+12,len(b));raw+=b
    emit('000/DESIRE',raw,zip(ascii_names,contents),'.000')
    for tag in ['SNN','DAT/GScripter']:
        snn=tag=='SNN';suffix='.snn' if snn else '';file=f'case{len(manifest):03}'+suffix
        indexed=bytearray(struct.pack('<I',2)) if snn else bytearray()
        payload=bytearray(b'initial gap|')
        for n,b in zip(names,contents):
            width=64 if snn else 32;row=bytearray(width+8);fill(row,0,n,width)
            struct.pack_into('<II',row,width,len(payload),len(b));payload+=b;indexed+=row
        (good/(Path(file).with_suffix('.inx') if snn else file+'.info')).write_bytes(indexed)
        emit(tag,payload,zip(names,contents),suffix)
    (root/'构造样本期望.json').write_text(json.dumps(manifest,ensure_ascii=False,indent=2),encoding='utf8')
    return manifest
if __name__=='__main__':print(len(create(sys.argv[1])))
