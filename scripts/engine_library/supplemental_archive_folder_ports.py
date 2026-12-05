"""Folder fixtures for legacy directory tables and stored or transformed entries."""

from io import BytesIO
from pathlib import Path
import hashlib
import struct
import sys
import zlib

from PIL import Image

from additional_archive_payload_folder_ports import make_wav
from legacy_archive_folder_ports import reserve, verify
from legacy_audio_folder_ports import half, pack
from verify_audio_folder_ports import dump, read


def fixed_bytes(name, width):
    encoded = name.encode("cp932")
    assert len(encoded) < width
    return encoded.ljust(width, b"\0")


def xor_key(data, key):
    return bytes(value ^ key for value in data)


def bitmap(image, codec):
    output = BytesIO()
    image.save(output, format=codec)
    return output.getvalue()


def pe_prefix():
    optional = reserve(224, {
        0: half(0x10b), 4: pack(512), 16: pack(0x1000, 0x1000, 0x2000),
        28: pack(0x400000, 4096, 512), 40: half(6, 0, 0, 0, 6, 0),
        56: pack(8192, 512), 68: half(2, 0), 72: pack(4096, 4096, 4096, 4096, 0, 16),
    })
    coff = b"PE\0\0" + half(0x14c, 1) + pack(0, 0, 0) + half(len(optional), 0x102)
    section = fixed_bytes(".text", 8) + pack(512, 0x1000, 512, 512, 0, 0, 0, 0x60000020)
    return reserve(1024, {0: b"MZ", 60: pack(128), 128: coff + optional + section})


def gxp_mask(data):
    key = bytes.fromhex("40212838a66e43a540212838a643a5643e652420466e74")
    return bytes(v ^ (i & 255) ^ key[i % len(key)] for i, v in enumerate(data))


def word_mask(data):
    key = len(data) // 4
    key = (key ^ (key << ((key & 7) + 8))) & 0xffffffff
    wire = bytearray(data)
    for offset in range(0, len(data) - 3, 4):
        value = struct.unpack_from("<I", data, offset)[0]
        struct.pack_into("<I", wire, offset, value ^ key)
        rotation = value % 24
        key = ((key << rotation) | (key >> (32 - rotation))) & 0xffffffff
    return bytes(wire)


def rfil_table(data):
    state = 0
    output = bytearray(data)
    for i in range(len(output)):
        state = (214013 * state + 2531011) & 0xffffffff
        output[i] ^= (state >> 16) & 255
    return output


def cpz1_mask(data):
    key = bytes.fromhex(
        "92cd97908cd78cd58b4b93fa9ad78cbf8cc98ceb8d698d8b8cd28cd68b6d8ce3"
        "8cfb8cd08cc88cf08bfe8caa8cf48b4b9c588cd396c88ccb8cce8cf38cd68b52"
    )
    return bytes(((v + 108) & 255) ^ key[i % len(key)] for i, v in enumerate(data))


def create(root):
    owners = read(root.parent / "封包第二十七批类型.json")
    cases = []
    voice = make_wav(1, 16000)
    wav_stereo = make_wav(2, 22050)
    chart = Image.new("RGB", (11, 7))
    chart.putdata([(17*i % 256, 67*i % 256, 53*i % 256) for i in range(77)])
    png, bmp, jpeg = (bitmap(chart, codec) for codec in ("PNG", "BMP", "JPEG"))
    script = "[scene]\nname=テスト\nvoice=vo_0002\n".encode("cp932")
    ordinary = [("vo_0002.wav", voice, "语音"), ("figure.png", png, "其他图像")]

    def sha(data):
        return hashlib.sha256(data).hexdigest()

    def emit(tag, filename, source, rows, variant, sides=(), mode=None):
        key = f"supplemental{len(cases) + 1:02}"
        target = root / "构造输入" / key / filename
        target.parent.mkdir(exist_ok=True, parents=True)
        target.write_bytes(source)
        expected = [
            dict(name=row[0], sha256=sha(row[1]).upper(), category=row[2], **(row[3] if len(row) > 3 else {}))
            for row in rows
        ]
        case = dict(id=key, tag=tag, owner=owners[tag], source=f"{key}/{filename}",
                    sourceSha256=sha(source), sample="构造文件", rows=expected, variant=variant)
        if mode:
            case["referenceMode"] = mode
        if sides:
            case["companionFiles"] = [dict(name=n, sha256=sha(data)) for n, data in sides]
            for name, data in sides:
                (target.parent / name).write_bytes(data)
        cases.append(case)

    inverted = zlib.compress(xor_key(png, 255))
    crg = reserve(80, {0: b"CMP\0", 76: pack(len(png))}) + inverted
    crg_index = (pack(128, len(voice)) + fixed_bytes(ordinary[0][0], 48) + pack(0) +
                 pack(128 + len(voice), len(crg)) + fixed_bytes(ordinary[1][0], 48) + pack(0))
    emit("DAT/CRG", "bundle.dat", b"CRG\0" + pack(2) + crg_index + voice + crg, ordinary,
         "原样条目与 CMP 压缩异或图像")

    comp = zlib.compress(png)
    names = [name.encode("ascii") for name, _, _ in ordinary]
    floor = 12 + sum(14 + len(name) for name in names)
    zlk = (pack(floor, len(voice), len(voice)) + bytes((0, len(names[0]))) + names[0] +
           pack(floor + len(voice), len(comp), len(png)) + bytes((1, len(names[1]))) + names[1])
    emit("ZLK", "bundle.zlk", b"ZLK " + pack(3, 2) + zlk + voice + comp, ordinary, "变长条目名与 zlib")

    names = [n.encode("ascii") + b"\0" for n, _, _ in ordinary]
    first_name = 52
    first_body = first_name + sum(map(len, names))
    gx_index = (half(1) + pack(first_name, first_body, len(voice), len(voice)) +
                half(2) + pack(first_name + len(names[0]), first_body + len(voice), len(comp), len(png)))
    gx = b"PARROT1.0\0" + half(2) + pack(first_body) + gx_index + b"".join(names) + voice + comp
    for ext in ("gx", "fx", "vx"):
        emit("GX", "bundle." + ext, gx, ordinary, ext.upper() + " 目录、原样音频与 zlib 画面")

    rows = [ordinary[0], ordinary[1], ("mmfs2.dll", b"placeholder library fixture", "其他资源")]
    mf = bytearray(reserve(32, {0: bytes.fromhex("7777777749874712"), 28: pack(len(rows))}))
    for i, (name, body, _) in enumerate(rows):
        data = zlib.compress(body) if i < 2 else body
        mf += half(len(name)) + name.encode("utf-16le") + pack(0, len(data)) + data
    emit("MFS", "standalone.mfs", bytes(mf), rows, "独立 MFS 文件与保留库条目")
    emit("MFS", "game.exe", pe_prefix() + mf, rows, "PE 节表后的 MFS，按封包目录读")

    qpk = b"QPK\0" + voice + b"CZL\0" + pack(len(comp), 0) + comp
    qpi = reserve(28, {0: b"QPI\0", 4: pack(3)}) + pack(4, len(voice), 4, 0, 4 + len(voice), 0x40000000 | len(png))
    qpk_rows = [("paired#00000", voice, "其他音频"), ("paired#00002", png, "其他图像")]
    emit("QPK", "paired.qpk", qpk, qpk_rows, "QPI 跳过空记录并解压 CZL", [("paired.qpi", qpi)])

    native_tga = bitmap(chart, "TGA")
    tga_wire = zlib.compress(native_tga)
    tga_archive = b"QPK\0CZL\0" + pack(len(tga_wire), 0) + tga_wire
    tga_index = reserve(28, {0: b"QPI\0", 4: pack(1)}) + pack(4, 0x40000000 | len(native_tga))
    emit("QPK", "TGA.qpk", tga_archive, [("TGA#00000.tga", native_tga, "其他图像")],
         "TGA 封包命名和 zlib 纹理", [("TGA.qpi", tga_index)])

    for mask in (0, 0x37):
        cpn = "!bundle.dat#./vo_0002.wav$0*{}+#figure.png${}*{}+".format(len(voice), len(voice), len(png))
        companion = bytes((mask,)) + xor_key(cpn.encode("cp932"), mask)
        emit("DAT/CPN", "bundle.dat", xor_key(voice + png, mask), ordinary,
             "CPN 明文索引" if not mask else "CPN 同作索引与定字节掩码", [("bundle.cpn", companion)])

    repeat_text = b"A" * 10 + b"\n"
    lzss = b"\x05A\xee\xf6\n"
    bnd = pack(2, 28, len(script), len(script), 28 + len(script), len(repeat_text), len(lzss)) + script + lzss
    emit("BND", "SCR.bnd", bnd, [("SCR#0000", script, "脚本与配置"), ("SCR#0001", repeat_text, "脚本与配置")],
         "原样脚本与带重叠引用的 LZSS", mode="original-reflection")

    mode_rows = [("picture.zero", bmp, 0), ("picture.one", jpeg, 1), ("chapter.txt", script, 3)]
    offset = 0
    companion = bytearray()
    tact = bytearray()
    for name, data, mode in mode_rows:
        companion += xor_key(name.encode("ascii"), 85).ljust(65, b"\0") + pack(offset) + bytes((mode,))
        tact += xor_key(data, 85) if mode == 3 else data
        offset += len(data)
    emit("ARC/Tactics/0", "bundle.arc", bytes(tact),
         [("picture.bmp", bmp, "其他图像"), ("picture.jpg", jpeg, "其他图像"), ("chapter.txt", script, "脚本与配置")],
         "同名 DLL 索引、BMP/JPEG 类型字段和脚本 XOR", [("bundle.arc.dll", bytes(companion))])

    melty = bytearray()
    for i, (name, body, _) in enumerate(ordinary):
        melty += pack(0 if i == 0 else len(voice), len(voice) if i == 0 else len(comp),
                      0xffffffff if i == 0 else len(body), len(name)) + name.encode("utf-16le")
    emit("PAK/MELTY", "bundle.pak", voice + comp + melty + pack(2, len(melty)), ordinary, "尾部 UTF-16 目录")

    raw_bmp = b"\0\0" + bmp[2:]
    rgba = chart.convert("RGBA").tobytes()
    bgra = b"".join(bytes((rgba[i+2], rgba[i+1], rgba[i], rgba[i+3])) for i in range(0, len(rgba), 4))
    raw_tsd = b"OLH for Win" + raw_bmp + voice
    emit("MCD/TSD", "bundle.mcd", raw_tsd + pack(11, len(bmp), 11 + len(bmp), len(voice), len(raw_tsd), 2),
         [("bundle#0000", bmp, "其他图像",
           dict(referenceSha256=sha(raw_bmp).upper(), expectedPixels=sha(rgba),
                expectedRefPixels=sha(bgra), previewOwner="GameRes|GameRes.BmpFormat")),
          ("bundle#0001", voice, "其他音频")], "尾部目录与重建 BMP 文件标识")

    gxp_rows = [ordinary[0], ("背景/色見本.png", png, "其他图像")]
    gxp_entries = []
    offset = 0
    for name, data, _ in gxp_rows:
        row = reserve(32 + 2*len(name), {0: pack(32 + 2*len(name), len(data)),
                                       12: pack(len(name)), 24: struct.pack("<Q", offset),
                                       32: name.encode("utf-16le")})
        gxp_entries.append(gxp_mask(row))
        offset += len(data)
    entries = b"".join(gxp_entries)
    gxp_header = reserve(48, {0: b"GXP\0", 24: pack(2), 40: struct.pack("<Q", 48 + len(entries))})
    emit("GXP", "bundle.gxp", gxp_header + entries + gxp_mask(voice) + gxp_mask(png), gxp_rows,
         "UTF-16 子目录与变位掩码")

    rows = [*ordinary, ("scene.s", script, "脚本与配置"), ("chapter.s", script+b"!", "脚本与配置")]
    offset = 16 + 48*len(rows)
    packed_index, packed_data = bytearray(), bytearray()
    for i, (name, body, _) in enumerate(rows):
        flags = 0x10000 if i in (1, 3) else 0
        packed_index += fixed_bytes(name, 32) + pack(offset, flags, len(body), len(body))
        body = xor_key(body, 255) if name.endswith(".s") else body
        packed_data += word_mask(body) if flags else body
        offset += len(body)
    emit("PACKDAT", "bundle.pak", b"PACKDAT." + pack(len(rows), 0) + packed_index + packed_data, rows,
         "原样、字轮转、脚本取反、两者组合")

    rfil_rows = [ordinary[0], ordinary[1], ("se_guide.wav", wav_stereo, "音效"), ("chapter.txt", script * 9, "脚本与配置")]
    for use_lcg in (0, 1234):
        offset = 16 + 64*len(rfil_rows)
        index, bodies = bytearray(), bytearray()
        for (name, data, _), mode in zip(rfil_rows, (0, 1, 4, 2)):
            index += fixed_bytes(name, 48) + pack(0, offset, len(data), mode)
            n = {0: 0, 1: len(data), 4: min(1024, len(data)), 2: (len(data)+99)//100}[mode]
            bodies += xor_key(data[:n], 0x7f) + data[n:]
            offset += len(data)
        if use_lcg:
            index = rfil_table(index)
        emit("BIN/RFIL", "bundle.bin", b"RFIL" + pack(0, len(rfil_rows), use_lcg) + index + bodies, rfil_rows,
             "混合条目模式与 LCG 目录" if use_lcg else "混合条目模式与原样目录")

    pss_header = reserve(48, {0: b"PSS0", 40: pack(10)})
    pss_body = pss_header + b"\x01Z\xdf\xe7"
    cpz_rows = [ordinary[0], ("scene.pss", pss_header + b"Z"*10, "脚本与配置")]
    wire = [voice, pss_body]
    offset = 0
    index = bytearray()
    for (name, _, _), body in zip(cpz_rows, wire):
        name = name.encode("ascii") + b"\0"
        index += pack(24 + len(name), len(body), offset, 0, 0, 0) + name
        offset += len(body)
    cpz1 = b"CPZ1" + pack(2, len(index), 0) + cpz1_mask(index) + b"".join(map(cpz1_mask, wire))
    emit("CPZ1", "bundle.cpz", cpz1, cpz_rows, "CPZ1 混合条目和 PSS0 重叠 LZ 引用")

    assert {case["tag"] for case in cases} == set(owners)
    dump(root / "构造样本期望.json", cases)


if __name__ == "__main__":
    root = Path(sys.argv[2])
    if sys.argv[1] == "create":
        create(root)
    else:
        raise SystemExit(verify(root, Path(sys.argv[3]), sys.argv[4:], sys.argv[1] == "recheck"))
