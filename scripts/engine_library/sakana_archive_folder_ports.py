"""Check SakanaGL index pairing, cipher and Zstandard payloads."""

import argparse
from pathlib import Path
import struct

from pc_archive_folder_ports import digest, dump, read, row, verify


SAKANA = "ArcExtra|GameRes.Formats.Sakana.SxOpener"
NPK = "ArcFormats|GameRes.Formats.NitroPlus.NpkOpener"
SAKANA_SCOPE = "SSXXDEFL 伴随索引，按卷大小选择，UTF-8 目录、原样、加密和 Zstandard 条目。"
NPK_SCOPE = ("NPK2 七组目录密钥、CBC 加密和原样/Deflate 混合分段；"
             "NPK3 原样和 Zstandard 压缩分段。")


def be(fmt, *values):
    return struct.pack(">" + fmt, *values)


def zstd_frame(data, run=False):
    size = len(data)
    descriptor = b"\x20" + bytes((size,)) if size < 256 else b"\x60" + struct.pack("<H", size - 256)
    block = ((size << 3) | (3 if run else 1)).to_bytes(3, "little")
    assert not run or len(set(data)) == 1
    return be("I", size) + bytes.fromhex("28B52FFD") + descriptor + block + (data[:1] if run else data)


def sx_transform(data, lower, upper):
    mask = (1 << 32) - 1

    def state(word):
        return (word ^ (word << 11)) & mask

    def combine(previous, word):
        mixed = state(word)
        return previous ^ mixed ^ ((mixed ^ (previous >> 11)) >> 8)

    v1 = state(upper ^ 0x075BCD15)
    v1 ^= v1 >> 8 ^ 0x0549139A
    v2 = combine(v1, lower ^ 0x159A55E5)
    v3 = v2 ^ (v2 >> 19) ^ 0x8E415C26
    v4 = v3 ^ (v3 >> 19) ^ 0x4D9D5BB8
    output = bytearray(data)
    for i in range(0, len(data) - 3, 4):
        first = combine(v4, v1)
        second = combine(first, v2)
        value, = struct.unpack_from("<I", data, i)
        struct.pack_into("<I", output, i, value ^ ((first >> 4) ^ (second << 12)) & mask)
        v1, v2, v3, v4 = v3, v4, first, second
    return bytes(output)


def pair(volumes, key):
    names = ["", "data"]
    entries = []
    directory = bytearray()
    bodies = []
    for volume, members in enumerate(volumes):
        body = bytearray()
        for name, flags, data in members:
            names.append(name)
            at = len(body)
            stored = zstd_frame(data, run=True) if flags & 3 else data
            if flags & 0x10 == 0:
                stored = sx_transform(stored, ((at >> 4) ^ (len(stored) << 16) ^ 0x2E76034B) & 0xffffffff,
                                      (len(stored) >> 16) ^ 0x2E6)
            directory += be("HHII", volume, flags, at // 16, len(stored))
            entries.append((len(names) - 1, len(entries)))
            body += stored + bytes(-len(stored) % 16)
        bodies.append(bytes(body))

    index = bytes(8) + be("I", len(names))
    for name in names:
        raw = name.encode("utf-8") + b"\0"
        index += bytes((len(raw),)) + raw
    index += be("I", len(entries)) + directory + be("H", len(volumes))
    index += b"".join(be("12xI24x", len(body) // 16) for body in bodies)
    index += be("HHiiHii", 0, 1, 0, -1, len(entries), 1, -1)
    index += b"".join(be("Hii", 0, name, i) for name, i in entries)
    packed = zstd_frame(index)
    cipher_key = key ^ (961 * (key + len(packed)) - 124789) ^ 0x2E76034B
    companion = (b"SSXXDEFL" + be("i4x", key) +
                 sx_transform(packed, cipher_key & 0xffffffff, ((cipher_key >> 32) & 0xffffffff) ^ 0x2E6))
    return bodies, companion


def create(root):
    cases = []

    def emit(id, name, index_name, variant, volumes, volume, key):
        source = f"{id}/{name}"
        path = root / "构造输入" / source
        path.parent.mkdir(parents=True, exist_ok=True)
        bodies, index = pair(volumes, key)
        path.write_bytes(bodies[volume])
        (path.parent / index_name).write_bytes(index)
        cases.append(dict(id=id, source=source, tag="SXSTORAGE", owner=SAKANA, sample="构造文件",
                          sourceSha256=digest(bodies[volume]), variant=variant,
                          scope=SAKANA_SCOPE,
                          rows=[row("data/" + member, payload) for member, _, payload in volumes[volume]]))

    emit("sx01", "game(01).sx", "game(00).sx", "单卷目录，明文与加密条目",
         [[("intro.txt", 0x10, b"Sakana plain text\r\n"),
           ("脚本.txt", 0, b"first encrypted entry, including its trailing bytes\r\n")]], 0, 0x1357294A)
    emit("sx02", "weekly-resource-data.sx", "weekly-resource(00).sx", "双卷按长选卷，压缩正文",
         [[("other.txt", 0x10, b"unused second volume")],
          [("packed.txt", 0x11, b"x" * 300), ("concealed.txt", 1, b"y" * 240),
           ("ending.txt", 0x10, b"Sakana ending")]], 1, -0x5529314)
    negatives = root / "反例" / "sx_witness"
    negatives.mkdir(parents=True, exist_ok=True)
    path = root / "构造输入" / cases[0]["source"]
    (negatives / path.name).write_bytes(path.read_bytes())
    index = (path.parent / "game(00).sx").read_bytes()
    (negatives / "game(00).sx").write_bytes(index[:-10])
    dump(root / "构造样本期望.json", cases)
    dump(root / "反例期望.json", [{"source": f"sx_witness/{path.name}", "owner": SAKANA}])


def add_npk_boundary(root, fixture):
    expected = read(root / "构造样本期望.json")
    original = read(root / "原版构造样本.json")
    source_case, = read(fixture / "构造样本期望.json")
    reference, = read(fixture / "原版构造样本.json")
    source = "npk3/" + Path(source_case["source"]).name
    path = root / "构造输入" / source
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes((fixture / "构造输入" / source_case["source"]).read_bytes())
    expected.append({**source_case, "id": "npk3", "source": source, "sample": "构造文件",
                     "scope": NPK_SCOPE, "scopeExpansion": True})
    original.append({**reference, "source": source})
    dump(root / "构造样本期望.json", expected)
    dump(root / "原版构造样本.json", original)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("action", choices=["create", "with-npk3", "verify", "baseline"])
    parser.add_argument("root", type=Path)
    parser.add_argument("target", nargs="?", type=Path)
    parser.add_argument("command", nargs="*")
    args = parser.parse_args()
    if args.action == "create":
        create(args.root)
    elif args.action == "with-npk3":
        add_npk_boundary(args.root, args.target)
    else:
        verify(args.root, args.target, args.command, args.action == "baseline",
               implementation="SakanaArchiveReaders.cs")
        report = args.target / "封包验收明细.json"
        if report.exists():
            rows = read(report)
            for case in rows:
                if case["owner"] == NPK:
                    case.update(implementation="NitroPlusArchiveReaders.cs", scopeExpansion=True, scope=NPK_SCOPE)
                else:
                    case["scope"] = SAKANA_SCOPE
            dump(report, rows)
