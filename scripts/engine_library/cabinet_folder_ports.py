"""Use an unmodified install cabinet and reconstruct independent cabinet test files."""
from pathlib import Path
from io import BytesIO
import hashlib
import os
import struct
import subprocess
import sys

from PIL import Image

from additional_archive_payload_folder_ports import make_wav
from legacy_archive_folder_ports import reserve, verify
from legacy_audio_folder_ports import half, pack
from verify_audio_folder_ports import dump, read


def sha(data):
    return hashlib.sha256(data).hexdigest()


def create(root,sample_root):
    owner=read(root.parent/"CAB类型.json")["CAB"]
    rows=[]
    win=Path(os.environ["SystemRoot"])/"System32"
    text=b"archive test asset\r\n"*2500
    wav=make_wav(1,16000)
    buffer=BytesIO()
    Image.new("RGB",(11,5),(40,70,140)).save(buffer,"PNG")
    png=buffer.getvalue()

    def record(rootname,leaf,data,entries,description,origin=None):
        folder=root/"构造输入"/rootname
        folder.mkdir(exist_ok=True,parents=True)
        (folder/leaf).write_bytes(data)
        info=dict(id=rootname,tag="CAB",owner=owner,source=f"{rootname}/{leaf}",
                 sourceSha256=sha(data),variant=description,rows=entries,
                 sample="实物原件" if origin else "构造文件")
        if origin:info["origin"]=str(origin)
        rows.append(info)

    names=[("voice_001.wav",wav,"语音"),("picture.png",png,"其他图像"),("notes.txt",b"fixture notes\r\n","脚本与配置")]
    records=bytearray()
    base=0
    for n,bytes_,_ in names:
        records+=pack(len(bytes_),base)+half(0,0x5922,0,0x20)+n.encode("ascii")+b"\0"
        base+=len(bytes_)
    body=b"".join(b for _,b,_ in names)
    start=44+len(records)
    length=start+len(body)+8
    fixed=reserve(36,{0:b"MSCF",8:pack(length),16:pack(44),24:b"\x03\x01"+half(1,len(names),0,1,0)})
    block=pack(0)+half(len(body),len(body))+body
    data=fixed+pack(start)+half(1,0)+records+block
    record("cab_store","bundle.cab",data,
           [dict(name=n,sha256=sha(b).upper(),category=c) for n,b,c in names],
           "存储文件夹、WAV、PNG 和文本文档")

    work=root/"构造素材"
    work.mkdir(exist_ok=True)
    (work/"packed.txt").write_bytes(text)
    for mode in ("MSZIP","LZX"):
        new=work/(mode+".cab")
        if not new.exists():
            subprocess.run([str(win/"makecab.exe"),"/D",f"CompressionType={mode}","packed.txt",new.name],
                           cwd=work,check=True,capture_output=True,timeout=30)
        record("cab_"+mode.lower(),"bundle.cab",new.read_bytes(),
               [dict(name="packed.txt",sha256=sha(text).upper(),category="脚本与配置")],
               mode+" 跨多个压缩块")

    candidates=[]
    for directory in sample_root.glob("*/nanacan/DirectX"):
        for path in directory.glob("*.cab"):
            length=path.stat().st_size
            if not 96<=length<512*1024:continue
            with path.open("rb") as stream:
                h=stream.read(36)
            if h.startswith(b"MSCF") and len(h)==36 and struct.unpack_from("<L",h,8)[0]<=length and \
                struct.unpack_from("<H",h,30)[0]&~4==0:
                candidates.append((length,path))
    unique=set()
    for _,p in sorted(candidates)[:12]:
        b=p.read_bytes()
        crc=sha(b)
        if crc in unique:continue
        unique.add(crc)
        key=f"cab_real_{len(unique):02d}"
        expand=root/"实物参考"/key
        expand.mkdir(parents=True,exist_ok=True)
        subprocess.run([str(win/"expand.exe"),"-F:*",str(p),str(expand)],check=True,capture_output=True,timeout=30)
        files=[]
        start=struct.unpack_from("<I",b,16)[0]
        count=struct.unpack_from("<H",b,28)[0]
        for _ in range(count):
            end=b.index(0,start+16)
            name=b[start+16:end].decode("ascii").replace("\\\\","/")
            expected=expand/name
            category={"wav":"其他音频","txt":"脚本与配置","ini":"脚本与配置","png":"其他图像"}.get(expected.suffix[1:].lower(),"其他资源")
            files.append(dict(name=name,sha256=sha(expected.read_bytes()).upper(),category=category))
            start=end+1
        if not files:continue
        record(key,p.name,b,files,"安装目录中随附的 Microsoft Cabinet",p)
        if len(unique)>=2:break
    assert any(row["sample"]=="实物原件" for row in rows)
    dump(root/"构造样本期望.json",rows)


if __name__=="__main__":
    op,root=sys.argv[1],Path(sys.argv[2])
    if op=="create":create(root,Path(sys.argv[3]))
    else:raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:]))
