from pathlib import Path
from concurrent.futures import ThreadPoolExecutor
from dataclasses import dataclass
from PIL import Image
import hashlib
import io
import json
import struct
import subprocess
import sys
import zlib

OWNER = "ArcFormats|GameRes.Formats.Emote.PsbOpener"
TAG = "PSB/EMOTE"
PNG = b"\x89PNG\r\n\x1a\n"
XP3 = "ArcFormats|GameRes.Formats.KiriKiri.Xp3Opener"

def read(path):
    return json.loads(path.read_text("utf-8-sig"))

def dump(path, data):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data, ensure_ascii=False, indent=2) + "\n", "utf-8")

def sha(data):
    return hashlib.sha256(data).hexdigest().upper()

def pack(*values):
    return struct.pack("<" + "I" * len(values), *values)

def pixels(img):
    return sha(img.convert("RGBA").tobytes("raw", "BGRA"))

def expect_image(name, dim, data, category, origin=(0, 0)):
    img = Image.frombytes("RGBA", dim, data, "raw", "BGRA")
    return dict(name=name, geometry=[*origin, *dim], pixels=pixels(img), category=category)

@dataclass
class Chunk:
    data: bytes
    extra: bool = False

def array(values):
    count = len(values)
    n = max(1, (count.bit_length() + 7) // 8)
    w = max(1, (max(values, default=0).bit_length() + 7) // 8)
    return bytes([12+n]) + count.to_bytes(n, "little") + bytes([12+w]) + b"".join(x.to_bytes(w, "little") for x in values)

def psb(version, tree, flags=0, key=None):
    nodes, strings = set(), []
    def collect(obj):
        if isinstance(obj, dict):
            nodes.update(obj)
            for value in obj.values():
                collect(value)
        elif isinstance(obj, list):
            for value in obj:
                collect(value)
        elif isinstance(obj, str) and obj not in strings:
            strings.append(obj)
    collect(tree)
    names = sorted(nodes)
    bases, parents, prefixes, leaves = {0: 256}, {}, {b"": 0}, []
    for i, name in enumerate(names):
        prior = 0
        prefix = b""
        for ch in name.encode("utf8"):
            prefix += bytes([ch])
            if prefix not in prefixes:
                index = bases[prior] + ch
                parents[index] = prior
                bases[index] = 256 * (len(prefixes) + 1)
                prefixes[prefix] = index
            prior = prefixes[prefix]
        leaf = bases[prior]
        leaves.append(leaf)
        parents[leaf] = prior
        bases[leaf] = i

    # Store the three arrays used by both forward and reverse name lookups.
    last = max(bases)
    name_blob = array([bases.get(i, 0) for i in range(last+1)])
    name_blob += array([parents.get(i, 1) for i in range(last+1)])
    name_blob += array(leaves)
    chunks, extra = [], []

    def node(obj):
        if isinstance(obj, dict):
            ordered = sorted(obj)
            children = [node(obj[n]) for n in ordered]
            offsets = [sum(len(x) for x in children[:i]) for i in range(len(children))]
            return b"\x21" + array([names.index(n) for n in ordered]) + array(offsets) + b"".join(children)
        if isinstance(obj, list):
            children = [node(v) for v in obj]
            offsets = [sum(len(x) for x in children[:i]) for i in range(len(children))]
            return b"\x20" + array(offsets) + b"".join(children)
        if isinstance(obj, Chunk):
            group = extra if obj.extra else chunks
            index = len(group)
            group.append(obj.data)
            return bytes([34 if obj.extra else 25, index])
        if isinstance(obj, str):
            return bytes([21, strings.index(obj)])
        if isinstance(obj, float):
            return b"\x1e" + struct.pack("<f", obj)
        if obj < 0:
            return b"\x08" + struct.pack("<i", obj)
        return b"\x05" + bytes([obj]) if obj <= 255 else b"\x06" + struct.pack("<H", obj)
    object_blob = node(tree)
    text = [s.encode("utf8")+b"\0" for s in strings]
    strings_table = array([sum(len(s) for s in text[:i]) for i in range(len(text))])
    header = {2:40, 3:44, 4:56}[version]
    data = bytearray(header)
    def part(block):
        start = len(data)
        data.extend(block)
        return start
    name_off = part(name_blob)
    root_off = part(object_blob)
    strings_off = part(strings_table)
    text_off = part(b"".join(text) or b"\0")
    if version == 4:
        extra_of = part(array([sum(len(x) for x in extra[:i]) for i in range(len(extra))]))
        extra_len = part(array([len(x) for x in extra]))
        extra_at = part(b"".join(extra))
        data[44:56] = pack(extra_of, extra_len, extra_at)
    offsets_off = part(array([sum(len(x) for x in chunks[:i]) for i in range(len(chunks))]))
    lengths_off = part(array([len(x) for x in chunks]))
    data_off = part(b"".join(chunks))
    data[:8] = b"PSB\0" + struct.pack("<HH", version, flags)
    data[8:40] = pack(0, name_off, strings_off, text_off, offsets_off, lengths_off, data_off, root_off)
    if key:
        state = [0x075BCD15, 0x159A55E5, 0x1F123BB5, key]
        next_bytes = []
        def transform(a, z):
            for i in range(a, z):
                if not next_bytes:
                    q = state[0] ^ ((state[0] << 11) & 0xffffffff)
                    n = q ^ state[3] ^ ((q ^ (state[3] >> 11)) >> 8)
                    state[:] = state[1:] + [n]
                    # The table stream consumes the low bytes until the current word is zero.
                    next_bytes.extend(n.to_bytes(4, "little").rstrip(b"\0") or b"\0")
                data[i] ^= next_bytes.pop(0)
        if flags & 1:transform(8, 56 if version == 4 else 40)
        if flags & 2 or version == 2:transform(name_off, offsets_off)
    return bytes(data)

def xh32(data):
    mask = (1 << 32) - 1
    p1,p2,p3,p4,p5 = 2654435761,2246822519,3266489917,668265263,374761393
    def rotate(n, bits):
        n &= mask
        return ((n << bits) | (n >> (32 - bits))) & mask
    p = 0
    value = p5
    if len(data) >= 16:
        lanes = [p1+p2,p2,0,-p1]
        while p + 16 <= len(data):
            for i,word in enumerate(struct.unpack_from("<4I",data,p)):
                lanes[i] = rotate(lanes[i] + word*p2, 13) * p1
            p += 16
        value = sum(rotate(v,s) for v,s in zip(lanes,[1,7,12,18]))
    value += len(data)
    while p + 4 <= len(data):
        value = rotate(value + struct.unpack_from("<I",data,p)[0]*p3, 17) * p4 & mask
        p += 4
    for octet in data[p:]:
        value = rotate(value + octet*p5, 11) * p1 & mask
    value = (value & mask) ^ ((value & mask) >> 15)
    value = value*p2 & mask
    value ^= value >> 13
    value = value*p3 & mask
    return (value ^ (value >> 16)) & mask

def lz4_frame_linked(data, literal):
    first = data.index(literal) + 1
    tail = data[first+len(literal)-1:]
    assert len(literal)==128 and 5<=len(tail)<15 and first<65536
    second = b"\x0f\x01\x00" + bytes([127-19, len(tail)<<4]) + tail
    desc = b"\x54\x40"
    stream = b"\x04\x22\x4d\x18" + desc + bytes([xh32(desc)>>8 & 255])
    for block, raw in [(data[:first], True), (second, False)]:
        stream += pack(len(block) | (0x80000000 if raw else 0)) + block + pack(xh32(block))
    return stream + pack(0, xh32(data))

def unframe_reference(data):
    assert data[:6] == b"\x04\x22\x4d\x18\x6c\x70"
    expected = struct.unpack_from("<Q", data, 6)[0]
    assert data[14] == xh32(data[4:14]) >> 8 & 255
    p = 15
    content = bytearray()
    while True:
        width = struct.unpack_from("<I", data, p)[0]
        p += 4
        if width == 0:
            break
        payload = data[p:p + (width & 0x7fffffff)]
        p += len(payload)
        if width & 0x80000000:
            content += payload
            continue
        block = bytearray()
        view = iter(payload)
        def size(n):
            if n == 15:
                while (tail := next(view)) == 255:
                    n += 255
                n += tail
            return n
        # The independent implementation consumes the token stream and materializes each block.
        for tag in view:
            count = size(tag >> 4)
            block.extend(next(view) for _ in range(count))
            try:
                lo = next(view)
            except StopIteration:
                break
            distance = lo + (next(view) << 8)
            amount = size(tag & 15) + 4
            assert 0 < distance <= len(block) and len(block) + amount <= 4 * 1024 * 1024
            period = bytes(block[-distance:])
            block.extend((period * ((amount + distance - 1) // distance))[:amount])
        assert len(block)<=4*1024*1024 and len(content)+len(block)<=expected
        content.extend(block)
    assert len(content) == expected and p + 4 == len(data)
    assert struct.unpack_from("<I",data,p)[0] == xh32(content)
    return bytes(content)

def xp3(name, payload):
    def section(tag,body):
        return tag + struct.pack("<Q",len(body)) + body
    n = name.encode("utf-16le")
    location = 19
    info = section(b"info", struct.pack("<IQQH",0,len(payload),len(payload),len(n)//2)+n)
    seg = section(b"segm",struct.pack("<IQQQ",0,location,len(payload),len(payload)))
    adlr = section(b"adlr",pack(zlib.adler32(payload)))
    index = section(b"File",info+seg+adlr)
    return b"XP3\r\n \n\x1a\x8bg\x01" + struct.pack("<Q",location+len(payload)) + payload + b"\0" + struct.pack("<Q",len(index)) + index

def create(root, real, keys):
    manifest = []
    def put(relative, data):
        target = root / relative
        target.parent.mkdir(parents=True,exist_ok=True)
        target.write_bytes(data)
        return relative
    def case(label, leaf, content, title, rows=None, origin=None, original=None):
        item=dict(id=label, tag=TAG, owner=OWNER, scope=title,
                  sample="实物原件" if origin else "构造文件",
                  source=put(f"输入/{label}/{leaf}",content), sourceSha256=sha(content))
        if rows is not None:item["rows"]=rows
        if origin:item["origin"]=origin
        if original is not None:item["referenceSource"]=put(f"原版对照输入/{label}.psb",original)
        manifest.append(item)
        return item

    sizes=(3,2)
    BGRA = bytes([20,50,100,255, 30,60,120,127, 70,65,80,64, 1,2,3,4,
                  40,45,60,224, 30,32,60,200, 14,24,92,0, 5,6,7,8])
    variants = [
        ("rgba", "RGBA8", BGRA, BGRA[:12]+BGRA[16:28]),
        ("luma", "L8", bytes(range(8)), bytes(b for i in (0,1,2,4,5,6) for b in (i,i,i,255))),
        ("lumaA", "A8L8", bytes(range(16)), bytes(b for i in (0,1,2,4,5,6) for b in (2*i,2*i,2*i,2*i+1))),
        ("rgb16", "RGBA4444", struct.pack("<H",0xC842)*8, bytes([34,68,136,204])*6),
        ("runs", "RL", bytes([0x80])+BGRA[:4]+bytes([2])+BGRA[16:28], BGRA[:4]*3+BGRA[16:28]),
        ("dxt", "DXT5", bytes([255,0,0,0,0,0,0,0])+struct.pack("<HHI",0xF800,0x001F,0), bytes([0,0,255,255])*6),
    ]
    tree = {"source": {name:{"texture":{"pixel":Chunk(stored),"type":kind,
             "width":4,"height":2,"truncated_width":3,"truncated_height":2}}
             for name,kind,stored,_ in variants}}
    expected = [expect_image(n,sizes,clear,"动画纹理") for n,_,_,clear in variants]
    container = psb(2, tree)
    case("sample00","tiles.psb",container,"E-mote 纹理表，六种编码、透明度与裁切",expected)

    for i,key in enumerate(keys):
        flags = (1,2,3)[i%3]
        obj = {"source":{"icons":{"icon":{"a":{"width":3.0,"height":2.0,"originX":-3.0,"originY":8.0,
                                          "pixel":Chunk(BGRA[:12]+BGRA[16:28])}}}}}
        rows = [expect_image("icons#a",sizes,BGRA[:12]+BGRA[16:28],"动画纹理",(-3,8))]
        case(f"key{i:02d}","icons.psbz",psb(3,obj,flags,key),
             f"本机第 {i+1} 组 PSB 表参数，v3 标志 {flags}，默认 RGBA8 图标与浮点坐标",rows)
    case("legacy00","icons.psp",psb(2,obj,0,keys[0]),"v2 保留明文版本字段的保护索引",rows)

    image = Image.frombytes("RGBA",sizes,BGRA[:12]+BGRA[16:28],"raw","BGRA")
    png = io.BytesIO()
    image.save(png,format="PNG")
    raw = png.getvalue()
    picture = {"100.tlg":Chunk(raw),"layers":[{"layer_id":100,"left":-12,"top":7,"width":3,"height":2}]}
    case("layer00","layer.pimg",psb(3,picture),"PIMG 图层头、负坐标和原始 PNG 签名",[
        dict(name="100.tlg",sha256=sha(raw),pixels=pixels(image),geometry=[-12,7,*sizes],category="分层图像")])
    extra = {"source":{"extra":{"texture":{"width":3,"height":2,"type":"RGBA8","pixel":Chunk(BGRA[:12]+BGRA[16:28],True)}}}}
    case("extra00","extra.dpak",psb(4,extra),"PSB v4 独立额外资源表",[
        expect_image("extra",sizes,BGRA[:12]+BGRA[16:28],"动画纹理")])

    tail=b"a"*128+b"sealend"
    raw_lz4 = psb(3,{"z.png":Chunk(raw),"z2.bin":Chunk(tail)})
    case("frame00","wrapped.psb",lz4_frame_linked(raw_lz4,b"a"*128),
         "LZ4 链接块、无声明大小、原样与回引、分块及内容校验",[
             dict(name="z.png",sha256=sha(raw),pixels=pixels(image),category="其他图像"),
             dict(name="z2.bin",sha256=sha(tail),category="其他资源")],original=raw_lz4)

    for item in read(real/"样本"/"载荷对照.json"):
        content=(real/"样本"/item["file"]).read_bytes()
        assert sha(content)==item["sha256"]
        label="real"+Path(item["file"]).stem
        original=unframe_reference(content) if label=="real10" else None
        case(label,item["name"].split("/")[-1],content,"素材区 XP3 中经校验取出的原始条目",
             origin=dict(archive=item["source"],entry=item["name"],sha256=item["sha256"]),original=original)
    dump(root/"目录验收输入.json",manifest)

    # Real PIMG and PSB payloads inside a miniature XP3 preserve both parent and child evidence.
    actual=next(x for x in manifest if x["id"]=="real01")
    name="ui/"+actual["origin"]["entry"]
    path=put("嵌套输入/01/data.xp3",xp3(name,(root/actual["source"]).read_bytes()))
    dump(root/"嵌套验收输入.json",dict(source=path,entry=name,case=actual["id"]))

def run_project(command, folder, to, run_scan=True):
    opts=["--rules-only"]
    if run_scan:
        subprocess.run([*command,"--scan",str(folder),"--report",str(to.with_suffix(".json")),*opts],
                       check=True,capture_output=True,timeout=120)
    subprocess.run([*command,"--extract",str(folder),"--output",str(to),"--no-compose",*opts],
                   check=True,capture_output=True,timeout=120)

def jsonl(path):
    return [json.loads(line) for line in path.read_text("utf-8-sig").splitlines()]

def verify(root,out,command):
    rows=read(root/"目录验收输入.json")
    original={x["id"]:x for x in read(root/"原版逐项核准.json")}
    out.mkdir(parents=True,exist_ok=True)
    def one(case):
        dest=out/case["id"]
        folder=(root/case["source"]).parent
        assert sha((root/case["source"]).read_bytes())==case["sourceSha256"]
        run_project(command,folder,dest)
        scan=read(dest.with_suffix(".json"))
        assert any(a["reader"]==OWNER and a["reason"]=="accepted" for a in scan["readerTrials"])
        assets=jsonl(dest/"assets.jsonl")
        organized={r["id"]:r for r in jsonl(dest/"整理结果"/"资源清单.jsonl")}
        expected={r["name"]:r for r in case.get("rows",[])}
        evidence=original.get(case["id"],{})
        ref={r["name"]:r for r in evidence.get("rows",[])}
        if case["sample"]=="实物原件":
            assert ref,evidence
        else:
            assert expected
        assert len(assets)==len(expected or ref)==len(organized)
        if ref:assert len(ref)==len(assets)
        for asset in assets:
            name=asset["originalName"]
            want=expected.get(name,{})
            origin=ref.get(name,{})
            if ref:assert name in ref,name
            record=organized[asset["id"]]
            dst=dest/"整理结果"/record["output"]
            assert dst.is_file()
            assert not asset["error"],asset["error"]
            assert sha(dst.read_bytes())==(asset["previewSha256"] or asset["sha256"])
            raw=Path(asset["rawPath"])
            if want.get("sha256"):assert sha(raw.read_bytes())==want["sha256"]
            texture=origin.get("format") not in (None,"TLG","stored")
            if origin and not texture:assert sha(raw.read_bytes())==origin["sha256"]
            geometry=want.get("geometry") or origin.get("geometry")
            if geometry and geometry[2]>0:
                actual=[asset["offsetX"],asset["offsetY"],asset.get("layerWidth",asset["width"]),asset.get("layerHeight",asset["height"])]
                assert actual==geometry,(actual,geometry,name)
            target_category=want.get("category")
            if not target_category and case["sample"]=="实物原件":
                target_category="动画纹理" if texture else "分层图像" if folder.joinpath(Path(case["source"]).name).suffix==".pimg" else "其他图像"
            if target_category:assert record["category"]==target_category,(record["category"],target_category,name)
            target_pixels=want.get("pixels") or origin.get("pixels")
            if want.get("pixels") and origin.get("pixels"):assert want["pixels"]==origin["pixels"],name
            if not target_pixels and raw.suffix.lower() in (".webp",".jpg"):
                with Image.open(raw) as im:target_pixels=pixels(im)
            if target_pixels:
                with Image.open(dst) as im:assert pixels(im)==target_pixels,(case["id"],name)
        result=read(dest/"运行结果.json")
        assert result["unreadablePackages"]==result["unexportedEntries"]==0
        assert not read(dest/"诊断"/"提取模块报告.json")["rejectedEntries"]
        expected_points=len(assets)
        return {**case,"entries":expected_points,"implementation":"PsbResources.cs、PsbResourceIndex.cs、Lz4Frame.cs",
                   "reference":"GARbro 原版对照目录、字节和支持的像素，WebP 另用 Pillow 核对" if ref else "独立构造的像素与区段数据"}

    def checked(c):
        try:return one(c)
        except Exception as e:return dict(error=repr(e),id=c["id"])
    with ThreadPoolExecutor(max_workers=2) as pool:
        result=list(pool.map(checked,rows))
    fail=[r for r in result if "error" in r]
    ok=[r for r in result if "error" not in r]
    dump(out/"通过.json",ok)
    dump(out/"待修.json",fail)
    for detail in fail:print(detail)
    print(f"{len(ok)} folders, {sum(r['entries'] for r in ok)} output objects, {len(fail)} failures")
    return int(bool(fail))

def nested(root,out,command):
    case=read(root/"嵌套验收输入.json")
    out.mkdir(parents=True,exist_ok=True)
    dest=out/"项目"
    folder=(root/case["source"]).parent
    run_project(command,folder,dest)
    assets=jsonl(dest/"assets.jsonl")
    row=next(x for x in assets if x["name"]==case["entry"])
    children=[x for x in assets if x.get("parentResource")==row["name"]]
    reference=next(x for x in read(root/"原版逐项核准.json") if x["id"]==case["case"])
    expected={r["name"]:r for r in reference["rows"]}
    assert len(children)==len(expected)==38 and len(assets)==len(expected)+1
    for a in children:
        assert a["sha256"]==expected[a["originalName"]]["sha256"] and a["category"]=="分层图像"
        assert a["previewPath"] and not a["error"]
    diag=read(dest/"诊断"/"封包覆盖报告.json")
    assert diag["directoryEntries"]==diag["exportedContent"]==1 and diag["otherExported"]==38 and diag["unexported"]==0
    dump(out/"结果.json",dict(parent=case["entry"],children=len(children),coverage=diag,
        run=dict(folder=str(folder),reference=str(dest))))
    scan=read(dest.with_suffix(".json"))
    owner=next(x["reader"] for x in scan["readerTrials"] if x["reason"]=="accepted")
    dump(out/"窗口输入.json",[dict(key="PSB嵌套_XP3",reader=owner,folder=str(folder),reference=str(dest))])
    print("XP3 directory entry and 38 nested PIMG layers separately confirmed.")

if __name__ == "__main__":
    root = Path(sys.argv[2])
    if sys.argv[1]=="create":
        create(root,Path(sys.argv[3]),read(Path(sys.argv[4])))
    elif sys.argv[1]=="nested":
        nested(root,Path(sys.argv[3]),sys.argv[4:])
    else:
        raise SystemExit(verify(root,Path(sys.argv[3]),sys.argv[4:]))
