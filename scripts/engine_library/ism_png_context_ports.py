"""Verify the PNG reader that runs inside ISA and ordinary PNG outside it."""
from pathlib import Path
from PIL import Image
import hashlib
import io
import json
import sys

from legacy_archive_folder_ports import pack, reserve
from legacy_audio_folder_ports import half
from verify_audio_folder_ports import dump, read, lines, run

OWNER="ArcFormats|GameRes.Formats.Ism.PngIsmFormat"
TAG="PNG/ISM"
ISA="ArcFormats|GameRes.Formats.ISM.IsaOpener"
def sha(data):return hashlib.sha256(data).hexdigest().upper()
def bitmap_bytes(image):
    buf=io.BytesIO()
    image.save(buf,format='PNG')
    return buf.getvalue()

def create(root):
    rgba=Image.new("RGBA",(7,4))
    rgba.putdata([(11*i%256,53*i%256,23*i%256,19+(i*13)%234) for i in range(28)])
    plain=rgba.convert("RGB")
    fixed=rgba.copy()
    fixed.putalpha(rgba.getchannel("A").point(lambda x:255-x))
    files=[("mask.png",bitmap_bytes(rgba),fixed),("scene.png",bitmap_bytes(plain),plain)]
    cases=[]
    for wide in (True,False):
        key="ism_wide" if wide else "ism_old"
        w=64 if wide else 32
        width=48 if wide else 12
        header=b"ISM ARCHIVED"+half(len(files),int(wide))
        index=bytearray()
        data=bytearray()
        for name,body,_ in files:
            raw=reserve(w,{0:name.encode('ascii'),width+4:pack(len(header)+w*len(files)+len(data),len(body))})
            index+=raw
            data+=body
        rel=Path("输入")/key/"bundle.isa"
        p=root/rel
        p.parent.mkdir(parents=True,exist_ok=True)
        p.write_bytes(header+index+data)
        rows=[dict(name=n,sha256=sha(b),rgba=sha(i.convert("RGBA").tobytes()),bgra=sha(i.convert("RGBA").tobytes("raw","BGRA")))
              for n,b,i in files]
        cases.append(dict(id=key,tag=TAG,owner=OWNER,source=rel.as_posix(),selected=rel.parent.as_posix(),
                          sourceSha256=sha(p.read_bytes()),sample="构造文件",origin=None,rows=rows,
                          variant="ISA 新式 64 字节目录" if wide else "ISA 旧式 32 字节目录"))
    bare=root/"散装对照"/"mask.png"
    bare.parent.mkdir(exist_ok=True)
    bare.write_bytes(files[0][1])
    dump(root/"ISA图像样本.json",cases)

def verify(root,out,cmd):
    plans=read(root/"ISA图像样本.json")
    refs={a["id"]:a for a in read(root/"原版ISA像素.json")}
    out.mkdir(exist_ok=True,parents=True)
    done=[]
    for c in plans:
        k=c["id"]
        folder=root/c["selected"]
        report=out/(k+".json")
        project=out/k
        run(*cmd,"--scan",folder,"--report",report,"--rules-only")
        run(*cmd,"--extract",folder,"--output",project,"--rules-only","--no-compose")
        accepted={r["reader"] for r in read(report)["readerTrials"] if r["reason"]=="accepted"}
        assert {ISA,OWNER}<=accepted,accepted
        assert sha((root/c["source"]).read_bytes())==c["sourceSha256"]
        assets=lines(project/"assets.jsonl")
        separate={a['id']:a for a in lines(project/"整理结果"/"资源清单.jsonl")}
        upstream=refs[k]
        assert "error" not in upstream,upstream
        assert len(assets)==len(separate)==len(c["rows"])==len(upstream["rows"])
        for asset,want,ref in zip(assets,c["rows"],upstream["rows"]):
            assert asset["payloadReader"]==OWNER and asset["originalName"]==want["name"]==ref["name"]
            assert asset["sha256"]==want["sha256"]==ref["sha256"]
            assert ref["bgra"]==want["bgra"] and not asset["error"],(k,ref,want)
            row=separate[asset["id"]]
            assert row["category"]=="其他图像"
            with Image.open(project/"整理结果"/row["output"]) as im:
                assert sha(im.convert("RGBA").tobytes())==want["rgba"],(k,want["name"])
        done.append({**c,"entries":len(assets),"implementation":"WrappedPictures.cs、CatalogArchives.cs",
                     "scope":"两种 ISA 目录中的 PNG，RGBA8 翻转透明度，RGB 保留原值。散装 PNG 正常识别。",
                     "reference":"原版 ISA 目录与载荷字节，原版图像读取器解码后的像素"})
    bare=out/"散装对照"
    run(*cmd,"--scan",root/"散装对照","--report",out/"散装扫描.json","--rules-only")
    run(*cmd,"--extract",root/"散装对照","--output",bare,"--rules-only","--no-compose")
    asset,=lines(bare/"assets.jsonl")
    assert asset["payloadReader"]=="GameRes|GameRes.PngFormat"
    assert asset["sha256"]==sha((root/"散装对照"/"mask.png").read_bytes())
    assert not any(row["reader"]==OWNER for row in read(out/"散装扫描.json")["readerTrials"])
    dump(out/"通过.json",done)
    print(f"1 type, {len(done)} ISA folders, isolated ordinary PNG unchanged")

if __name__=="__main__":
    root=Path(sys.argv[2])
    if sys.argv[1]=="create":create(root)
    else:verify(root,Path(sys.argv[3]),sys.argv[4:])
