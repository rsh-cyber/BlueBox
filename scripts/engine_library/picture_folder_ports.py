"""Exercise original images and reconstructed wrappers via ordinary folder selection."""
from pathlib import Path
import concurrent.futures,gzip,hashlib,io,json,struct,sys,zipfile,zlib
from PIL import Image
from verify_audio_folder_ports import read,lines,dump,digest,run
def create(root):
    root.mkdir(parents=True,exist_ok=True)
    owners=read(root.parent/'图像类型.json')
    entries=[]
    def write(path,b):
        p=root/path;p.parent.mkdir(parents=True,exist_ok=True);p.write_bytes(b)
    sources=json.load(gzip.open(root.parent/'素材区文件头.json.gz','rt',encoding='utf8'))
    def emit(tag,suffix,raw,normal,codec,variant='',origin=None):
        key=tag.replace('/','_')+'_'+str(len(entries))
        folder=Path('文件夹')/key
        leaf=Path(*origin.relative_to(origin.anchor).parts[2:]) if origin else Path('picture'+suffix)
        src=folder/leaf; canonical=Path('凭据')/(key+'.'+codec.lower())
        write(src,raw);write(canonical,normal)
        with Image.open(io.BytesIO(normal)) as im:
            w,h=im.size;dg=hashlib.sha256(im.convert('RGBA').tobytes()).hexdigest()
        entries.append(dict(id=key,owner=owners[tag],tag=tag,selected=folder.as_posix(),source=src.as_posix(),canonical=canonical.as_posix(),canonicalOwner=owners[codec],expectedPixels=dg,width=w,height=h,variant=variant,origin=str(origin) if origin else None,sample='实物原件' if origin else '构造文件',sourceSha256=hashlib.sha256(raw).hexdigest(),entries=1))
    for tag,suffix in [('JPEG','.jpg'),('PNG','.png'),('BMP','.bmp'),('PNG','.mai')]:
        sig={'PNG':b'\x89PNG','BMP':b'BM','JPEG':b'\xff\xd8\xff'}[tag]
        file=next(Path(p) for p,n,h in sorted(sources,key=lambda row:abs(row[1]-15000)) if Path(p).suffix.lower()==suffix and bytes.fromhex(h).startswith(sig))
        b=file.read_bytes();emit(tag,suffix,b,b,tag,'保留原名与相对路径',file)
    im=Image.new('RGB',(11,7));im.putdata([((11*n)%256,(137*n)%256,(83*n)%256) for n in range(77)])
    def encoded(fmt):
        mem=io.BytesIO();im.save(mem,fmt);return mem.getvalue()
    bmp=encoded('BMP');png=encoded('PNG');jpeg=encoded('JPEG')
    def b(tag,suffix,data,v=''):emit(tag,suffix,data,bmp,'BMP',v)
    def p(tag,suffix,data):emit(tag,suffix,data,png,'PNG')
    for tag,suffix,magic in [('ALO','.alo',b'\0\0'),('NGW','.ngw',b'NG'),('GDF','.gdf',b'GD')]:b(tag,suffix,magic+bmp[2:])
    for magic in [b'MB',b'MC',b'MK',b'CL',b'XX']:b('BMP/MB','.gra',magic+bmp[2:],magic.decode())
    b('GGF','.ggf',struct.pack('<II',*im.size)+bmp)
    b('BMZ','.bmz',b'ZLC3'+struct.pack('<I',len(bmp))+zlib.compress(bmp))
    b('BRG','.brg',bytes(x^255 for x in bmp))
    p('PNX','.pnx',bytes(x^0x68 for x in png))
    p('PRG','.prg',bytes(x^255 for x in png))
    p('P/4AG','.p',png[2:])
    p('PSM','.psm',bytes([237])+png[1:])
    p('PNX/ZENOS','.pnx',b'\x89PNX\0\0\0\0'+png[8:])
    p('MGF','.mgf',b'MalieGF\0'+png[8:])
    p('GEF','.gef',b'\0\1\1\0'+struct.pack('<II',*im.size)+png)
    p('PGA','.pga',b'PGA'+bytes(x^y for x,y in zip(png[8:16],b'PGAECODE'))+png[16:])
    emit('JPG/HIDDEN','.jpg',b'\0\xff\xfd'+bytes(97)+jpeg,jpeg,'JPEG')
    folder=root/'混合封包';folder.mkdir(exist_ok=True)
    with zipfile.ZipFile(folder/'pictures.zip','w',zipfile.ZIP_DEFLATED) as z:
        for c in entries:z.write(root/c['source'],c['id']+'/'+Path(c['source']).name)
    bad=bytearray(png);bad[-5]^=1
    write('反例/invalid.prg',bytes(x^255 for x in bad))
    write('反例/invalid.ggf',struct.pack('<II',42,7)+bmp)
    write('反例/invalid.bmz',b'ZLC3'+struct.pack('<I',0xffffffff)+zlib.compress(bmp))
    assert {c['tag'] for c in entries}==set(owners)
    dump(root/'图片样本.json',entries)
def verify(root,out,cmd):
    cases=read(root/'图片样本.json');refs={r['id']:r for r in read(root/'原版像素对照.json')}
    out.mkdir(exist_ok=True,parents=True)
    def select(c):
        key=c['id'];src=root/c['selected']
        run(*cmd,'--scan',src,'--report',out/(key+'.json'),'--rules-only')
        run(*cmd,'--extract',src,'--output',out/key,'--rules-only','--no-compose')
    with concurrent.futures.ThreadPoolExecutor(max_workers=3) as pool:
        list(pool.map(select,cases+[dict(id='mixed',selected='混合封包')]))
    run(*cmd,'--scan',root/'反例','--report',out/'反例.json','--rules-only')
    assert not any(t['result']=='header-read' for t in read(out/'反例.json')['readerTrials'])
    mixed=out/'mixed';ma={Path(a['originalName']).parts[0]:a for a in lines(mixed/'assets.jsonl')}
    mo={x['id']:x for x in lines(mixed/'整理结果/资源清单.jsonl')}
    assert len(ma)==len(mo)==sum(c.get('nested',True) for c in cases)
    reports=[]
    for c in cases:
        key=c['id'];tag=c['tag'];ref=refs[key];src=root/c['source'];folder=root/c['selected']
        assert ref.get('owner')==c['owner'] and ref['decoded']==ref['expected'],(key,ref)
        scan=read(out/(key+'.json'))
        assert Path(scan['selectedFolder']).resolve()==folder.resolve() and any(t['reader']==c['owner'] and Path(t['source'])==src.relative_to(folder) and t['result']=='header-read' for t in scan['readerTrials']),(key,scan['readerTrials'])
        project=out/key
        files=lines(project/'assets.jsonl')
        organized={r['id']:r for r in lines(project/'整理结果/资源清单.jsonl')}
        companions={Path(item['path']):item['sha256'] for item in c.get('expectedCompanions',[])}
        if companions:
            a,=(item for item in files if Path(item['package'])==src.relative_to(folder))
        else:
            a,=files
        assert len(files)==len(organized)==1+len(companions),(key,files)
        for item in files:
            if item is a:continue
            assert item['kind']=='image' and not item['error'] and item['sha256']==companions[Path(item['package'])]
            tile=project/'整理结果'/organized[item['id']]['output']
            assert organized[item['id']]['category']=='其他图像'
            assert digest(tile).upper()==(item.get('previewSha256') or item['sha256'])
        r=organized[a['id']]
        outputs=[(a,r,project)]
        if c.get('nested',True): outputs.append((ma[key],mo[ma[key]['id']],mixed))
        for asset,index,base in outputs:
            assert asset['kind']=='image' and not asset['error'] and asset.get('payloadReader')==c['owner'],(key,asset)
            assert digest(Path(asset['rawPath']))==c['sourceSha256']
            if 'expectedOffset' in c:assert [asset['offsetX'],asset['offsetY']]==c['expectedOffset'],(key,asset)
            dest=base/'整理结果'/index['output']; assert dest.suffix.lower() in ('.jpg','.jpeg','.png','.bmp') and index['category'] not in ('其他','脚本与文案','视频'),(key,index)
            if c.get('expectedCategory'):assert index['category']==c['expectedCategory'],(key,index)
            with Image.open(dest) as im:
                assert im.size==(c['width'],c['height']) and hashlib.sha256(im.convert('RGBA').tobytes()).hexdigest()==c['expectedPixels'],(key,dest)
        assert read(project/'运行结果.json')['unexportedEntries']==0 and not read(project/'整理结果/整理报告.json').get('issues')
        mode=ref.get("referenceMode","original")
        assert mode==c.get("referenceMode","original")
        desc=(c.get('referenceNote','原版未实现此分支，按布局和独立像素基准核对') if mode=="source-layout" else
              "直接调用本机未登记的 GARbro 类型，逐像素核对" if mode=="original-reflection" else
              "GARbro 读取并逐像素核对，独立复读整理图像")
        reports.append({**c,'reference':desc,'referenceMode':mode,'referencePixels':ref['decoded'],
            'implementation':'WrappedPictures.cs','scope':'所列图像布局，实解并校验画面尺寸及像素。','category':r['category'],'packaged':True})
    dump(out/'图片验收明细.json',reports);print(len({r['tag'] for r in reports}),'types;',len(reports),'folders;',len(ma),'nested')
if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':create(root)
    else:verify(root,Path(sys.argv[3]),sys.argv[4:])
