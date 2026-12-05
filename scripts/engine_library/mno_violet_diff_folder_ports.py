"""Verify M no Violet differential images and same-directory base images."""
from hashlib import sha256
from io import BytesIO
from pathlib import Path
from struct import pack
import sys
import zipfile

from PIL import Image

from legacy_archive_folder_ports import lzss
from verify_audio_folder_ports import digest, dump, lines, read, run


OWNER = 'ArcFormats|GameRes.Formats.MnoViolet.DifFormat'


def png(width,height,pixels):
    image=Image.new('RGBA',(width,height))
    image.putdata(pixels)
    out=BytesIO()
    image.save(out,format='PNG')
    return out.getvalue(),sha256(image.tobytes()).hexdigest()


def build(root):
    cases=[]
    negative=[]

    def write(relative,data):
        target=root/relative
        target.parent.mkdir(parents=True,exist_ok=True)
        target.write_bytes(data)

    for suffix,width,height,stem in (('.png',3,4,'snow'),('.gra',5,3,'雪')):
        colors=[((i*17+143)&255,(i*23+65)&255,(i*13+74)&255,255) for i in range(width*height)]
        pitch=(width*3+3)&~3
        bottom_up=bytearray()
        for y in range(height-1,-1,-1):
            bottom_up+=b''.join(bytes(p[:3][::-1]) for p in colors[y*width:(y+1)*width])
            bottom_up+=bytes(pitch-3*width)
        if suffix=='.gra':
            compressed=lzss(bottom_up)
            base=b'gra\0'+pack('<4I',width,height,len(compressed),len(bottom_up))+compressed
        else:
            base,_=png(width,height,colors)

        edits=[(1,b'\x14\x21\x92\x47\x72'),(pitch-2,b'\xf7\x63\xae\x0b\x3e\x88'),
               (pitch*(height-1)+4,b'\xb9\xc3\x5d')]
        indexes=lzss(b''.join(pack('<2I',at,len(data)) for at,data in edits))
        delta=lzss(b''.join(data for at,data in edits))
        compressed_patch=b'dif\0'+stem.encode('cp932').ljust(100,b'\0')+pack(
            '<5I',len(indexes),len(edits)*8,len(delta),sum(len(data) for at,data in edits),len(edits))
        patch=compressed_patch+indexes+delta

        for at,pixels in edits:
            bottom_up[at:at+len(pixels)]=pixels
        altered=[]
        for y in range(height-1,-1,-1):
            for x in range(width):
                at=y*pitch+3*x
                altered.append((*bottom_up[at:at+3][::-1],255))

        key='mnv_'+suffix[1:]
        directory=Path('文件夹')/key
        basename=stem+suffix
        source=directory/'scene.dif'
        reference=directory/basename
        canonical=Path('预期像素')/(key+'.png')
        expected,claimed=png(width,height,altered)
        write(source,patch)
        write(reference,base)
        write(canonical,expected)
        archive=root/'混合封包'/(key+'.zip')
        archive.parent.mkdir(exist_ok=True)
        with zipfile.ZipFile(archive,'w',zipfile.ZIP_DEFLATED) as z:
            z.writestr(key+'/scene.dif',patch)
            z.writestr(key+'/'+basename,base)
            if suffix=='.png':
                z.writestr('別のフォルダ/'+basename,base)
        cases.append(dict(id=key,tag='DIF/MnV',owner=OWNER,source=source.as_posix(),selected=directory.as_posix(),
                          companion=reference.as_posix(),companionName=basename,canonical=canonical.as_posix(),
                          canonicalOwner='GameRes|GameRes.PngFormat',width=width,height=height,expectedPixels=claimed,
                          sourceSha256=sha256(patch).hexdigest(),sample='构造文件',origin=None,entries=2,
                          variant='GRA 底图、CP932 名称、行填充与分段覆盖' if suffix=='.gra' else 'PNG 同目录底图、奇宽行距及分段覆盖'))
        if suffix=='.png':
            negative.extend([
                ('missing',patch,()),
                ('ambiguous',patch,((basename,base),(stem+'.bmp',base))),
                ('diff_eof',patch[:-1],((basename,base),)),
                ('outside_patch',compressed_patch+lzss(pack('<2I',10000,5)+
                    b''.join(pack('<2I',at,len(data)) for at,data in edits[1:]))+delta,((basename,base),)),
            ])
    dump(root/'图片样本.json',cases)
    for group,patch,companions in negative:
        folder=Path('反例')/group
        write(folder/'scene.dif',patch)
        for name,data in companions:
            write(folder/name,data)
        archive=root/'反例封包'/(group+'.zip')
        archive.parent.mkdir(exist_ok=True)
        with zipfile.ZipFile(archive,'w',zipfile.ZIP_DEFLATED) as z:
            z.writestr(group+'/scene.dif',patch)
            for name,data in companions:
                z.writestr(group+'/'+name,data)


def paired_asset(project,source):
    assets=lines(project/'assets.jsonl')
    indexes={a['id']:a for a in lines(project/'整理结果'/'资源清单.jsonl')}
    asset,=(a for a in assets if str(a.get('originalName') or a['name']).replace('\\','/').endswith(source))
    return asset,project/'整理结果'/indexes[asset['id']]['output'],indexes[asset['id']]['category']


def verify(root,out,cmd):
    out.mkdir(parents=True,exist_ok=True)
    cases=read(root/'图片样本.json')
    refs={r['id']:r for r in read(root/'原版像素对照.json')}
    records=[]
    for c in cases:
        key=c['id']
        ref=refs[key]
        assert ref['owner']==OWNER and ref['decoded']==ref['expected'],(key,ref)
        loose=root/c['selected']
        report=out/(key+'.json')
        run(*cmd,'--scan',loose,'--report',report,'--rules-only')
        assert any(r['reader']==OWNER and r['result']=='header-read' and r['source']=='scene.dif'
                   for r in read(report)['readerTrials']),(key,read(report))
        for folder,suffix,source in ((loose,'','scene.dif'),(root/'混合封包','_zip',key+'/scene.dif')):
            project=out/(key+suffix)
            run(*cmd,'--extract',folder,'--output',project,'--rules-only','--no-compose')
            asset,path,category=paired_asset(project,source)
            assert asset.get('payloadReader')==OWNER and asset['kind']=='image' and not asset['error'],asset
            assert digest(Path(asset['rawPath']))==c['sourceSha256'],asset
            with Image.open(path) as image:
                assert image.size==(c['width'],c['height']) and sha256(image.convert('RGBA').tobytes()).hexdigest()==c['expectedPixels'],(key,path)
            assert read(project/'运行结果.json')['unexportedEntries']==0
            assert not read(project/'整理结果'/'整理报告.json').get('issues'),project
        records.append(dict(**c,reference='GARbro 同目录底图并逐像素核对',referenceMode='original',
                            referencePixels=ref['decoded'],implementation='DifferenceImages.cs',scope=c['variant'],
                            category=category,packaged=True))
    reports=out/'反例.json'
    run(*cmd,'--scan',root/'反例','--report',reports,'--rules-only')
    assert not any(r['reader']==OWNER and r['result']=='header-read' for r in read(reports)['readerTrials'])
    for name in ('反例','反例封包'):
        project=out/name
        run(*cmd,'--extract',root/name,'--output',project,'--rules-only','--no-compose')
        assert not any(a.get('payloadReader')==OWNER and not a['error'] for a in lines(project/'assets.jsonl'))
    dump(out/'图片验收明细.json',records)
    print(len(records),'folder and ZIP cases')


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        build(root)
    else:
        raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:]))
