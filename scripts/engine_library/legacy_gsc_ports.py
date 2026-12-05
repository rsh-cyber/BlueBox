"""Verify GSC directory order and repeated offsets through both ordinary folder and archive paths."""
from pathlib import Path
import hashlib
import struct
import sys
import zipfile

from script_folder_ports import verify
from verify_audio_folder_ports import dump


def create(root):
    root.mkdir(parents=True,exist_ok=True)
    owner="ArcFormats|GameRes.Formats.Liar.GscFormat"
    dump(root.parent/"脚本类型.json",{"GSC":owner})
    cases=[]
    for i,(extra,code,footer) in enumerate(((b"",b"",b""),(b"\x00\x30\x10\x40",b"\x12\x80\x05",b"\x21\x90"))):
        key=f"gsc_{i+1}"
        folder=Path("脚本输入")/key
        source=folder/"event.gsc"
        physical=["入口Ａ","二つ目の台詞","帰り道"]
        words=[w.encode("cp932")+b"\0" for w in physical]
        offsets=[0,len(words[0]),len(words[0])+len(words[1])]
        ordered=[2,0,2,1,0]
        index=struct.pack("<5I",*(offsets[n] for n in ordered))
        text=b"".join(words)
        header=20+len(extra)
        length=header+len(code)+len(index)+len(text)+len(footer)
        data=struct.pack("<5I",length,header,len(code),len(index),len(text))+extra+code+index+text+footer
        target=root/source
        target.parent.mkdir(parents=True,exist_ok=True)
        target.write_bytes(data)
        expected=Path("期望")/(key+".json")
        (root/expected).parent.mkdir(exist_ok=True)
        dump(root/expected,dict(headerSize=header,codeSize=len(code),indexSize=len(index),textSize=len(text),footerSize=len(footer),
            rows=[dict(slot=pos,id=pos,offset=offsets[n],text=physical[n]) for pos,n in enumerate(ordered)]))
        cases.append(dict(id=key,owner=owner,tag="GSC",source=source.as_posix(),selected=folder.as_posix(),expected=expected.as_posix(),
                          sample="构造文件",entries=1,variant="重复偏移，带字节码和后缀" if extra else "重复偏移，20 字节头",
                          sourceSha256=hashlib.sha256(data).hexdigest()))
    dump(root/"脚本样本.json",cases)
    mixed=root/"混合封包"
    mixed.mkdir(exist_ok=True)
    with zipfile.ZipFile(mixed/"scripts.zip","w",zipfile.ZIP_DEFLATED) as archive:
        for c in cases:archive.write(root/c["source"],c["id"]+"/event.gsc")
    bad=root/"反例"
    bad.mkdir(exist_ok=True)
    raw=bytearray(data)
    struct.pack_into("<I",raw,header+len(code),len(text)+1)
    (bad/"index_outside.gsc").write_bytes(raw)
    raw=bytearray(data)
    raw[header+len(code)+len(index):header+len(code)+len(index)+len(text)]=b"a"*len(text)
    (bad/"terminator_missing.gsc").write_bytes(raw)


if __name__=="__main__":
    root=Path(sys.argv[2])
    if sys.argv[1]=="create":
        create(root)
    else:
        verify(root,Path(sys.argv[3]),sys.argv[4:])
