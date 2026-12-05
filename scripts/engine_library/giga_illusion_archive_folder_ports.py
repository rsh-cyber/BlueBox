"""Verify Giga's fixed layouts."""

import argparse
import gzip
import json
from pathlib import Path
import re
import struct

from pc_archive_folder_ports import digest, dump, read, row, verify

OWNERS = {
    "ALL/GIGA": "ArcLegacy|GameRes.Formats.Giga.AllOpener",
}
SCOPES = {
    "ALL/GIGA": "本机原版为五个文件名提供的固定 273 目录，按表导出及 Giga 游程回引。全表验收采用 ALLMAP.273。",
}


def giga_maps(source):
    text = source.read_text(encoding="utf-8-sig")
    slots = list(re.finditer(r'"(\w+\.273)", new List<Entry>\(\) \{', text))
    result = {}
    for i, label in enumerate(slots):
        limit = slots[i + 1].start() if i + 1 < len(slots) else len(text)
        rows = re.findall(r'new (PackedEntry|Entry) \{([^}]*)\}', text[label.end():limit])
        values = []
        for kind, item in rows:
            fields = dict(re.findall(r'(\w+) = (0x[\da-fA-F]+|\d+|"[^"]*"|true)', item))
            assert "Name" in fields and "Size" in fields and "Offset" in fields
            values.append(dict(Name=fields["Name"][1:-1], Offset=int(fields["Offset"], 0),
                               Size=int(fields["Size"], 0),
                               Expanded=int(fields["UnpackedSize"], 0) if kind == "PackedEntry" else 0))
        result[label[1]] = values
    assert len(result) == 5 and sum(map(len, result.values())) == 1948
    return result


def repeated(size, color):
    if size <= 8:
        return bytes(4) + bytes((color,)) * size
    ops = [(True, bytes((color,)))] * 8
    remaining = size - 8
    while remaining:
        count = min(remaining, 273)
        if count < 3:
            ops.extend([(True, bytes((color,)))] * count)
        elif count < 18:
            ops.append((False, struct.pack("<H", (count - 2) << 12)))
        else:
            ops.append((False, bytes((0, 0, count - 18))))
        remaining -= count
    result = bytearray(struct.pack("<I", len(ops)))
    for start in range(0, len(ops), 8):
        block = ops[start:start + 8]
        result.append(sum(1 << i for i, (raw, _) in enumerate(block) if raw))
        for _, packet in block:
            result += packet
    return result


def make_giga(entries):
    stored = bytearray(max(e["Offset"] + e["Size"] for e in entries))
    rows = []
    for i, e in enumerate(entries):
        color = 130 + i % 50
        output = bytes((color,)) * (e["Expanded"] or e["Size"])
        body = repeated(e["Expanded"], color) if e["Expanded"] else output
        assert len(body) <= e["Size"], (e, len(body))
        stored[e["Offset"]:e["Offset"] + len(body)] = body
        rows.append(row(e["Name"], output, "其他资源"))
    return stored, rows


def create(root, table_source):
    maps = giga_maps(table_source)
    cases = []

    def emit(key, tag, name, body, rows, variant):
        path = root / "构造输入" / key / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(body)
        cases.append(dict(id=key, source=f"{key}/{name}", tag=tag, owner=OWNERS[tag], variant=variant,
                          sample="构造文件", sourceSha256=digest(body), rows=rows))

    output, rows = make_giga(maps["ALLMAP.273"])
    emit("allmap", "ALL/GIGA", "ALLMAP.273", output, rows, "固定名称目录的 784 项")
    bad = root / "反例"
    bad.mkdir(parents=True, exist_ok=True)
    (bad / "ALLMAP.273").write_bytes(bytes(32))
    dump(root / "构造样本期望.json", cases)
    dump(root / "反例期望.json", [{"source": "ALLMAP.273"}])
    with (root / "Giga273Layouts.json.gz").open("wb") as raw:
        with gzip.GzipFile(filename="", fileobj=raw, mode="wb", mtime=0) as output:
            output.write(json.dumps(maps, ensure_ascii=False, separators=(",", ":")).encode("utf-8"))


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("action", choices=["create", "verify", "baseline"])
    parser.add_argument("root", type=Path)
    parser.add_argument("output", type=Path, nargs="?")
    parser.add_argument("command", nargs="*")
    args = parser.parse_args()
    if args.action == "create":
        create(args.root, args.output)
    else:
        verify(args.root, args.output, args.command, args.action == "baseline", implementation="GigaArchive.cs")
        report = args.output / "封包验收明细.json"
        if report.exists():
            rows = read(report)
            for case in rows:
                case["scope"] = SCOPES[case["tag"]]
            dump(report, rows)
