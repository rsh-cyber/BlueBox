"""Check Unity legacy companion tables and DSM assets without using game binaries."""
from pathlib import Path
import base64
import hashlib
import io
import struct
import subprocess
import sys

from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes
from PIL import Image

from fairytale_and_aqua_folder_ports import make_voice
from legacy_archive_folder_ports import verify
from verify_audio_folder_ports import dump, read, run


def sha(data):
    return hashlib.sha256(data).hexdigest().upper()


def img(fmt,color):
    b=io.BytesIO()
    im=Image.new('RGB',(10,6),color)
    im.save(b,fmt)
    return b.getvalue()


def dsm(data,bom=True):
    material=hashlib.pbkdf2_hmac('sha1',b'pass','saltは必ず8バイト以上'.encode(),1000,48)
    n=16-len(data)%16
    worker=Cipher(algorithms.AES(material[:32]),modes.CBC(material[32:])).encryptor()
    packed=base64.b64encode(worker.update(data+bytes([n])*n)+worker.finalize())
    return (b'\xef\xbb\xbf' if bom else b'')+b'\r\n'.join(packed[i:i+37] for i in range(0,len(packed),37))


def create(root,writer):
    root.mkdir(exist_ok=True,parents=True)
    types=read(root.parent/'封包第四十二批类型.json')
    plans=[]
    png=img('PNG',(17,65,28))
    bmp=img('BMP',(109,12,201))
    wave=make_voice()
    small='設定｜選択肢'.encode()

    def emit(tag,name,data,rows,variant):
        case='case'+str(len(plans)+1).zfill(3)
        src=Path(case)/name
        path=root/'构造输入'/src
        path.parent.mkdir(exist_ok=True,parents=True)
        path.write_bytes(data)
        plans.append(dict(id=case,source=src.as_posix(),tag=tag,owner=types[tag],
                          rows=[dict(name=n,category=c,sha256=sha(v)) for n,v,c in rows],
                          variant=variant,sample='构造文件'))
        return path

    def linker(name,rows,variant):
        layout=bytearray(b'gap_test')
        indexes={}
        for i,(label,body,_) in reversed(list(enumerate(rows))):
            indexes[i]=(len(layout),len(body))
            layout+=body+b'\0PAD'
        dat=emit('BYTES/UNITY',name,layout,rows,variant)
        out=root/'生成索引'
        out.mkdir(exist_ok=True)
        tsv=out/(dat.parent.name+'.tsv')
        tsv.write_text(''.join(f'{label}\t{indexes[i][0]}\t{indexes[i][1]}\n'
                               for i,(label,_,__) in enumerate(rows)),encoding='utf8')
        inf=dat.with_name(name[:-len('DAT.bytes')]+'INF.bytes')
        subprocess.run([str(writer),str(tsv),str(inf)],capture_output=True,check=True,timeout=10)
        return inf
    linker('CGDAT.bytes',[('場面/A',png,'其他图像'),('場面/B',bmp,'其他图像'),
           ('sources.txt',small,'脚本与配置')],'空槽、反序存储、UTF-8 条目名称和实际媒体标识')
    linker('WAVEDAT.bytes',[('voice/一',wave,'语音'),('readme.txt',b'options','脚本与配置')],
           '2 条语音和配置引用，分类按已验证数据')
    extended=[(f'img_{i:03d}.png',png,'其他图像') for i in range(130)]
    inf=linker('CGDAT.bytes',extended,'130 个成员复用类布局，列表末尾长空槽和名字检查')
    for body in (small,('キャラクター,台詞\r\nナレーター,おはよう。\r\n'*4).encode()):
        emit('DSM/UNITY','data.dsm',dsm(body),[('data.txt',body,'脚本与配置')],
             'UTF-8 BOM、折行 Base64 与文字字节核验')

    bad=root/'反例'
    bad.mkdir(exist_ok=True)
    (bad/'CGDAT.bytes').write_bytes(png+b'\0padding')
    (bad/'CGINF.bytes').write_bytes(inf.read_bytes()[:-13])
    (bad/'data.dsm').write_bytes(b'\xef\xbb\xbfTHIS IS NOT BASE64')
    aliases=root/'脚本入口'
    aliases.mkdir(exist_ok=True)
    (aliases/'data.dsm').write_bytes(dsm(b'\x00\x81\x1f\x13\xfe'))
    dump(root/'构造样本期望.json',plans)


if __name__=='__main__':
    root=Path(sys.argv[2])
    if sys.argv[1]=='create':
        create(root,Path(sys.argv[3]))
    else:
        out=Path(sys.argv[3])
        code=verify(root,out,sys.argv[4:],sys.argv[1]=='recheck')
        if code==0:
            run(*sys.argv[4:],'--scan',root/'反例','--report',out/'反例.json','--rules-only')
            owners={case['owner'] for case in read(root/'构造样本期望.json')}
            assert not any(row['reader'] in owners and row['reason']=='accepted'
                           for row in read(out/'反例.json')['readerTrials'])
            run(*sys.argv[4:],'--scan',root/'脚本入口','--report',out/'二进制脚本.json','--rules-only')
            assert any(row['reader'].endswith('DsmConverter') and row['reason']=='accepted'
                       for row in read(out/'二进制脚本.json')['readerTrials'])
        raise SystemExit(code)
