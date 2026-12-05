"""Archive fixtures and end-to-end acceptance for additional legacy directories."""
import concurrent.futures
import hashlib
import io
import json
from pathlib import Path
import struct
import sys
import zlib

from PIL import Image

from legacy_audio_folder_ports import pack, half, lzss, xor
from verify_audio_folder_ports import dump, read, lines, digest, run

def field(text,length,encoding="cp932"):
    data=text.encode(encoding)
    assert len(data)<=length
    return data.ljust(length,b"\0")

def reserve(size,fields):
    result=bytearray(size)
    for pos,data in fields.items():
        assert 0<=pos<=size-len(data)
        result[pos:pos+len(data)]=data
    return bytes(result)

def synth(root):
    root.mkdir(parents=True,exist_ok=True)
    records={x["tag"]:x for x in read(root.parent/"封包批次类型.json")}
    wave=(root.parent/"音频批次/已知载荷/WAZ_17.wav")
    if not wave.exists():
        cases=read(root.parent/"音频批次/本轮样本.json")
        wave=root.parent/"音频批次"/next(c for c in cases if c["tag"]=="WAZ")["expected"]
    a=wave.read_bytes()
    tone=(root.parent/"音频批次/已知载荷/basis.ogg").read_bytes()
    image=Image.new("RGB",(15,7))
    image.putdata([((i*13)%256,(i*89)%256,(i*53)%256) for i in range(105)])
    def data(ext):
        f=io.BytesIO()
        image.save(f,ext)
        return f.getvalue()
    b=data("PNG")
    bmp=data("BMP")
    cases=[]
    def emit(tag,blob,rows,extension="",variant="",leaf=None,origin=None):
        key=f"case{len(cases)+1:03d}"
        filename=leaf or (key+extension)
        source=(Path(key)/filename).as_posix()
        src=root/"构造输入"/source
        src.parent.mkdir(exist_ok=True,parents=True)
        src.write_bytes(blob)
        evidence=[dict(name=name,sha256=hashlib.sha256(content).hexdigest().upper(),category=category) for name,content,category in rows]
        cases.append(dict(id=key,tag=tag,owner=records[tag]["owner"],source=source,variant=variant,rows=evidence,
                          sourceSha256=digest(src),sample="实物原件" if origin else "构造文件",origin=origin))
    normal=[("VO_1.wav",a,"语音"),("BG_1.png",b,"其他图像")]
    def fixed(tag,header,width,nlen,pa,sz,base=0,cpos=0,cwidth=4,extension=".dat",leaf=None,alter=None,entries=normal,mask=0,rolling=False):
        count=len(entries)
        head=bytearray(header)
        if cpos>=0:
            head[cpos:cpos+cwidth]=count.to_bytes(cwidth,"little")
        at=len(head)+width*count
        rows=[]
        payload=bytearray()
        for i,(name,src,_) in enumerate(entries):
            o=pa
            row=bytearray(width)
            name_at=8 if tag=="CRM" else 0
            row[name_at:name_at+nlen]=field(name,nlen)
            if not rolling:
                row[o:o+4]=pack(at+len(payload)-base)
            raw=alter(src) if alter else src
            if sz>=0:
                row[sz:sz+4]=pack(len(src) if alter else len(raw))
            rows.append(xor(row,mask))
            payload.extend(raw)
        emit(tag,head+b"".join(rows)+payload,entries,extension,leaf=leaf)
    fixed("CRM",reserve(16,{0:b"CRXB"}),32,24,0,-1,cpos=8,extension=".crm")
    fixed("KPC",reserve(32,{0:b"SCRPACK1",12:pack(64)}),32,24,24,28,cpos=8,extension=".kpc",mask=0x45)
    fixed("DAT/yanepack",reserve(12,{0:b"yanepack"}),40,32,32,36,cpos=8)
    fixed("ARC/SILKY'S",bytes(4),40,32,32,36,extension=".arc")
    fixed("DAT/VALKYRIA",pack(536),268,260,260,264,base=540,cpos=-1)
    fixed("DAT/ANKH",bytes(4),20,12,16,12)
    fixed("PCK/CIRCUS",reserve(20,{4:pack(148)}),64,56,56,60,extension=".pck")
    fixed("PAK/cromwell",reserve(20,{0:b"Graphic PackData"}),20,12,12,16,cpos=16,extension=".pak",alter=zlib.compress)
    fixed("SDA/MMFASS",reserve(8,{0:b"SA",4:pack(64)}),28,20,20,24,cpos=-1,base=64,extension=".sda")
    emit("DAT/MIK01",reserve(16,{0:b"MIK01\x1a\0",8:half(2),10:pack(16+len(a)+len(b))})+a+b+
         field(normal[0][0],12)+pack(len(a))+field(normal[1][0],12)+pack(len(b)),normal,".dat")

    length=48+sum(len(name.encode("cp932"))+1 for name,_,_ in normal)
    table=bytearray()
    names=bytearray()
    bodies=bytearray()
    for name,blob,_ in normal:
        table.extend(pack(48+len(names),length+len(bodies),len(blob)))
        names.extend(name.encode("cp932")+bytes(1))
        bodies.extend(blob)
    emit("BIN/ABEL",reserve(24,{0:pack(length+len(bodies),2,length),20:pack(24)})+table+names+bodies,normal,".bin")

    def with_names(tag,head,entry_width,names,entries,positions=None):
        names_at=len(head)+entry_width*len(entries)
        start=names_at+len(names)
        table=bytearray()
        body=bytearray()
        for name,blob,_ in entries:
            table.extend(pack(start+len(body),len(blob))+bytes(entry_width-8))
            body.extend(blob)
        b=bytearray(head)
        if positions:
            idx,n=positions
            b[idx:idx+4]=pack(names_at)
            b[n:n+4]=pack(len(names))
        emit(tag,b+table+names+body,entries,".dat")
    joined=b"".join(n.encode("cp932")+bytes(1) for n,_,_ in normal)
    with_names("DAT/ACHV",reserve(20,{0:b"ACHV",12:pack(2,len(joined))}),16,joined,normal)
    joined_lines=b"".join(n.encode("cp932")+b"\r\n" for n,_,_ in normal)
    with_names("CFP/CAPYBARA",reserve(32,{0:b"CAPYBARA DAT 002"}),12,joined_lines,normal,(20,24))
    with_names("DAT/CAPYBARA",reserve(24,{0:b"CAPYBARA DAT 001"}),8,joined_lines,normal,(16,20))

    for v in (1,2):
        payload=a+b
        table=bytearray()
        strings=bytearray()
        keys=[(">media",0,0),(normal[0][0],16,len(a)),(normal[1][0],16+len(a),len(b)),("<",0,0)]
        for name,at,length in keys:
            if v==1:
                table.extend(field(name,32)+pack(at,length))
            else:
                table.extend(pack(len(strings),at,length))
                strings.extend(name.encode("cp932")+b"\0")
        emit("BSA",reserve(16,{0:b"BSArc\0",8:half(v,len(keys)),12:pack(16+len(payload))})+payload+table+strings,
             [("media/"+n,x,"其他音频" if c=="语音" else c) for n,x,c in normal],".bsa",f"版本 {v}")

    seed=37
    mask=half((101*seed+778)&65535)
    records_plain=reserve(144,{0:field("VO_1.wav",128),128:pack(len(a)),136:pack(0)})+reserve(144,{0:field("BG_1.png",128),128:pack(len(b)),136:pack(len(a))})
    enc=bytes(x^mask[i&1] for i,x in enumerate(records_plain))
    emit("AQA",reserve(24,{0:b"AQA ",8:pack(seed,2)})+enc+a+b,normal,".aqa")

    folders=field("snd",4)+pack(0)+field("pic",4)+pack(1)
    start=16+48+len(folders)
    tbl=field("VO_1.wav",16)+pack(start,len(a))+field("BG_1.png",16)+pack(start+len(a),len(b))
    emit("MAI",reserve(16,{0:b"MAI\n",4:pack(start+len(a)+len(b),2),13:b"\x02",14:half(2)})+tbl+folders+a+b,
         [("snd/VO_1.wav",a,"其他音频"),("pic/BG_1.png",b,"其他图像")],".mai","带目录表")
    names=[item[0].encode("utf-16le") for item in normal]
    tail=b"".join(pack(len(n))+n+pack(len(row[1])) for n,row in zip(names,normal))
    emit("ARC/ONE-UP",b"\0ARC"+pack(12+len(tail),2)+tail+a+b,normal,".arc")
    names=[n.encode("cp932") for n,_,_ in normal]
    def length_rows(tag,header,prefix,layout,extension):
        start=len(header)+sum(prefix+len(n)+8 for n in names)
        tail=bytearray()
        payload=bytearray()
        for n,(_,d,_) in zip(names,normal):
            tail.extend(layout(n,start+len(payload),len(d)))
            payload.extend(d)
        assert len(header)+len(tail)==start
        emit(tag,header+tail+payload,normal,extension)
    length_rows("PACK2/Palette",b"\x05PACK2"+pack(2),1,lambda n,o,s:bytes([len(n)])+xor(n,255)+pack(o,s),".pak")
    length_rows("MGD",reserve(34,{0:b"MGD",32:half(2)}),2,lambda n,o,s:bytes([0,len(n)])+n+pack(s,o),".mgd")
    length_rows("DAT/EGO/0",pack(sum(len(n)+12 for n in names)),4,lambda n,o,s:pack(len(n)+12,o,s)+n,".dat")
    end=4+24+len(b"".join(n+b"\0" for n in names))
    tbl=pack(2)+pack(0,end,len(a))+pack(0,end+len(a),len(b))+b"".join(n+b"\0" for n in names)
    emit("PCK",tbl+a+b,normal,".pck")
    end=4+sum(len(n)+1+8 for n in names)
    tbl=pack(2)+names[0]+b"\0"+struct.pack("<q",end)+names[1]+b"\0"+struct.pack("<q",end+len(a))
    emit("ARC/KISS",tbl+a+b,normal,".arc")

    emit("CCF",b'CCf"'+pack(2,0,len(a))+a+b,[("clip#0000.wav",a,"其他音频"),("clip#0001.png",b,"其他图像")],leaf="clip.pak")
    emit("ARY",pack(2,16,16+len(a),16+len(a)+len(b))+a+b,
         [("library#0000.wav",a,"其他音频"),("library#0001.png",b,"其他图像")],leaf="library.ary")
    emit("RAD",pack(2,12,12+len(b))+b+b,[("atlas#000",b,"其他图像"),("atlas#001",b,"其他图像")],leaf="atlas.rad")
    emit("NSC",b"NSCF"+pack(16,16+len(a),16+len(a)+len(b))+a+b,
         [("music#0000.wav",a,"音乐"),("music#0001.png",b,"其他图像")],leaf="music.nsc")
    off=32
    emit("OPK",b"VoiceOggPackFile"+pack(2,off,off+len(tone),off+2*len(tone))+tone+tone+field("vo01",8)+field("vo02",8),
         [("vo01.ogg",tone,"语音"),("vo02.ogg",tone,"语音")],".opk")
    pma=pack(2)+b"\0"+bmp+b"\0"+bmp
    emit("PMA",xor(zlib.compress(pma),0x21),[("pics#0.bmp",bmp,"其他图像"),("pics#1.bmp",bmp,"其他图像")],leaf="pics.pma")
    packed=bytearray(lzss(a,0x20))
    for i in range(len(packed)-1):
        packed[i+1]^=1^packed[i]
        packed[i]^=0x23^packed[i+1]
    emit("DAT/NNNN",b"NNNN"+pack(len(a))+packed,[("VO_pack.dat",a,"语音")],leaf="VO_pack.dat")

    def kaas_pcm(b):
        return pack(len(b))+half(0x800,0)+pack(22050,0x84be2329)+b
    pc=kaas_pcm(bytes(range(128)))
    emit("PB",reserve(32,{0:pack(2),16:pack(32,len(pc),32+len(pc),len(pc))})+pc+pc,
         [("0000",pc,"其他音频"),("0001",pc,"其他音频")],".pb")
    emit("LPK/KOGADO",reserve(0x2800,{0:field("VO_1.wav",16)+field("BG_1.png",16),0x2000:pack(0,len(a),len(a)+len(b))})+a+b,normal,".lpk")

    def tagged(value):
        return b"\x04"+value.to_bytes(4,"big")
    start=15+sum(18+len(n) for n in names)
    idx=b"".join(tagged(start+sum(len(x[1]) for x in normal[:i]))+tagged(len(row[1]))+tagged(len(row[1]))+b"\0\0"+n+b"\0" for i,(row,n) in enumerate(zip(normal,names)))
    emit("XPK",b"XPK1\x1a"+bytes(5)+tagged(2)+idx+a+b,normal,".xpk")

    name_sizes=[b"mask",b"front"]
    index=b"".join(reserve(18,{8:b"\x20",9:pack(i*len(b),len(b)),17:bytes([len(n)])})+n for i,n in enumerate(name_sizes))
    emit("LWG",reserve(24,{0:b"LG\x01\0",4:pack(7,15,2),20:pack(len(index))})+index+pack(2*len(b))+b+b,
         [("mask.wcg",b,"其他图像"),("front.wcg",b,"其他图像")],".lwg")
    keyhead=reserve(64,{0:pack(64,2,0,1),36:pack(64,len(a),64+len(a),len(b))})
    emit("PAK/KEY",keyhead+a+b,[("00000.wav",a,"其他音频"),("00001.png",b,"其他图像")],".pak","无独立名称表")
    b2=a
    start=72
    idx=field("VO",4)+half(1,2)+pack(3,start,len(a))+field("VO",4)+half(1,3)+pack(4,start+len(a),len(a))
    emit("VPK1",reserve(32,{0:b"VPK1",4:pack(32+len(a)*2,2,40)})+idx+a+b2,
         [("VO_01_2_003.wav",a,"语音"),("VO_01_3_004.wav",a,"语音")],".vpk")

    table=68+2*424
    start=table+2*36
    emit("WSM4",reserve(start,{0:b"WSM4",4:pack(start,0,2,table,2),68:field("VO_1.wav",64),492:field("VO_2.wav",64),
                       table:pack(start,len(a)),table+36:pack(start+len(a),len(a))})+a+a,
         [("VO_1.wav",a,"语音"),("VO_2.wav",a,"语音")],".wsm")
    seraph=pack(len(b))+b+pack(len(b))+b
    emit("MC/SERAPH",reserve(20,{4:b"MC",8:pack(2),16:pack(len(seraph))})+seraph,
         [("frame#0000.cb",b,"其他图像"),("frame#0001.cb",b,"其他图像")],leaf="frame.mc")
    emit("DAT/SCN",reserve(0x1400,{0:field("VO_1.wav",32)+pack(0,len(a)),40:field("BG_1.png",32)+pack(len(a),len(b))})+a+b,normal,leaf="scn.dat")
    pak=lzss(a)
    length=sum(13+len(n) for n in names)
    idx=b""
    for j,n in enumerate(names):
        payload_size=len(pak) if j==0 else len(b)
        orig_len=len(a) if j==0 else len(b)
        offset=4+length+(0 if j==0 else len(pak))
        idx+=bytes([len(n)])+bytes((x-(len(n)-i))&255 for i,x in enumerate(n))+struct.pack(">III",payload_size,orig_len,offset)
    emit("ARC/AZURITE",pack(length)+idx+pak+b,normal,".arc","原始条目及 LZSS 条目")
    for width in (44,68,100):
        fixed("MNV",bytes(4),width+8,width,width+4,width,extension=".mnv")

    def malie(wide, rows):
        if wide:
            ns=[field(row[0],68,"utf-16le") for row in rows]
            pos=16+sum(len(n)+12 for n in ns)
            table=b""
            for n,(_,body) in zip(ns,rows):
                table+=n+struct.pack("<Iq",len(body),pos)
                pos+=len(body)
            return b"LIBU"+pack(0,len(rows),0)+table+b"".join(a for _,a in rows)
        pos=16+48*len(rows)
        table=b""
        for name,body in rows:
            table+=field(name,36)+pack(len(body),pos,0)
            pos+=len(body)
        return b"LIB\0"+pack(0,len(rows),0)+table+b"".join(a for _,a in rows)
    for wide in (False,True):
        box=malie(wide,[("sound",malie(wide,[("VO_1.wav",a)])),("BG_1.png",b)])
        emit("LIBU" if wide else "LIB",box,[("sound/VO_1.wav",a,"其他音频"),normal[1]],".libu" if wide else ".lib","嵌套目录")
    emit("IFX",reserve(65536,{0:b"e\0\0\0",32:half(1,0)+pack(65536,len(a)),48:half(2,0)+pack(65536+len(a),len(b))})+a+b,
         [("bundle#00000.wav",a,"其他音频"),("bundle#00001.png",b,"其他图像")],leaf="bundle.ifx")

    real_manifest=root/"已核实实物.json"
    if real_manifest.exists():
        for case in read(real_manifest):
            source=Path(case["origin"])
            assert digest(source)==case["sourceSha256"]
            key=f"case{len(cases)+1:03d}"
            filename=source.name
            new=root/"构造输入"/key/filename
            new.parent.mkdir(parents=True,exist_ok=True)
            new.write_bytes(source.read_bytes())
            cases.append({**case,"id":key,"source":(Path(key)/filename).as_posix(),"sample":"实物原件"})
    assert {a["tag"] for a in cases}==set(records)
    dump(root/"构造样本期望.json",cases)

def verify(root,result,command, recheck=False):
    cases=read(root/"构造样本期望.json")
    references={row["source"]:row for row in read(root/"原版构造样本.json")}
    result.mkdir(exist_ok=True,parents=True)
    def select(c):
        folder=root/c["selected"] if c.get("selected") else (root/"构造输入"/c["source"]).parent
        run(*command,"--scan",folder,"--report",result/(c["id"]+".json"),"--rules-only")
        run(*command,"--extract",folder,"--output",result/c["id"],"--rules-only","--no-compose")
    if not recheck:
        with concurrent.futures.ThreadPoolExecutor(max_workers=3) as pool:list(pool.map(select,cases))
    done=[]
    errors=[]
    for case in cases:
        try:
            key=case["id"];tag=case["tag"]
            report=read(result/(key+".json"))
            assert any(r["reader"]==case["owner"] and r["reason"]=="accepted" for r in report["readerTrials"]),report["readerTrials"][:6]
            p=result/key
            source=references[case["source"]]
            assert source.get("owner")==case["owner"],source
            files=lines(p/"assets.jsonl")
            organized={r["id"]:r for r in lines(p/"整理结果"/"资源清单.jsonl")}
            if case.get("companionRows"):
                primary=case["primaryPackage"]
                additional=[a for a in files if a["package"]!=primary]
                assert len(additional)==len(case["companionRows"]),additional
                for a,expected in zip(additional,case["companionRows"]):
                    assert a["package"]==expected["package"] and a["originalName"]==expected["name"],a
                    assert a["sha256"]==expected["sha256"] and not a["error"],a
                    organized_file=p/"整理结果"/organized[a["id"]]["output"]
                    assert digest(organized_file).upper()==(a.get("previewSha256") or a["sha256"])
                files=[a for a in files if a["package"]==primary]
            assert len(files)==len(case["rows"])==len(source["rows"])
            for asset, want, ref in zip(files,case["rows"],source["rows"]):
                assert asset["originalName"].replace("\\","/")==want["name"].replace("\\","/")==ref["name"].replace("\\","/"), (asset["originalName"],want["name"],ref["name"])
                assert ref["sha256"]==want.get("referenceSha256",want.get("sha256")), (ref,want)
                if "sha256" in want:
                    assert asset["sha256"]==want["sha256"],(asset["sha256"],want)
                else:
                    assert want.get("expectedPixels"),want
                if "geometry" in want:
                    shape=[asset[k] for k in ("offsetX","offsetY","width","height")]
                    assert shape==want["geometry"],(shape,want["geometry"])
                got=organized[asset["id"]]
                assert got["category"]==want["category"],(got["category"],want["category"],got["output"])
                organized_file=p/"整理结果"/got["output"]
                assert digest(organized_file).upper()==(asset.get("videoSha256") or asset.get("previewSha256") or asset["sha256"])
                if want.get("expectedVideo"):
                    assert organized_file.suffix==".mp4"
                    with organized_file.open("rb") as stream:
                        assert stream.read(12)[4:8]==b"ftyp"
                if want.get("expectedRefPixels"):
                    assert ref["pixels"]==want["expectedRefPixels"],(ref,want)
                if want.get("expectedPixels"):
                    assert asset.get("payloadReader")==want["previewOwner"] and not asset["error"]
                    with Image.open(organized_file) as image:
                        assert hashlib.sha256(image.convert("RGBA").tobytes()).hexdigest()==want["expectedPixels"]
            result_doc=read(p/"运行结果.json")
            assert result_doc["unreadablePackages"]==result_doc["unexportedEntries"]==0
            ref_mode=source.get("referenceMode","original")
            implementation="LegacyArchives.cs、LegacyArchiveDirectories.cs"
            if case["id"].startswith("b") or case["tag"]=="AM2":
                implementation="LegacyArchiveLayouts.cs、LegacyArchiveAdditional.cs"
            if case["id"].startswith("eng"):
                implementation="EngineArchiveDirectories.cs、EngineArchiveCompression.cs"
            if case["id"].startswith("index"):
                implementation="IndexedArchiveDirectories.cs、IndexedArchiveCompanions.cs"
            record={k:v for k,v in case.items() if k!="referenceMode"}
            done.append(dict(**record, entries=len(files), implementation=implementation,
                        scope="已核验所列目录、压缩或伴随索引布局，独立检索、逐项提取并核对整理后的文件。",
                        referenceMode=ref_mode,
                        reference=("公开源码布局，独立读取核对名称、偏移与载荷字节" if ref_mode=="source-layout" else
                                   "直接调用本机未登记的 GARbro 类型，逐项核对" if ref_mode=="original-reflection" else "GARbro 目录名称和逐项字节一致")))
        except (AssertionError,FileNotFoundError,ValueError,KeyError) as e:
            errors.append(dict(tag=case["tag"],id=case["id"],error=str(e)[:850]))
            print(case["tag"],case["id"],str(e)[:450])
    dump(result/"通过.json",done)
    dump(result/"待修.json",errors)
    print(len({c["owner"] for c in done}), "types passed",len(done),"samples",len(errors),"failures")
    return int(bool(errors))

if __name__=="__main__":
    root=Path(sys.argv[2])
    if sys.argv[1]=="create":synth(root)
    else:raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:],sys.argv[1]=="recheck"))
