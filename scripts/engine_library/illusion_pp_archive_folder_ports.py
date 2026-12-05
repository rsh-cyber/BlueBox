"""Build and verify versioned Illusion PP archives through normal folder import."""

import argparse
from pathlib import Path
import struct
import sys


OWNER = "ArcFormats|GameRes.Formats.Illusion.PpOpener"
TAG = "PP/ILLUSION"


def pp_mask(data):
    start = bytes.fromhex("FA497B1CF94D830A")
    step = bytes.fromhex("3AE387C2BD1EA6FE")
    return bytes(byte ^ ((start[i % 8] + (i // 8 + 1) * step[i % 8]) & 255)
                 for i, byte in enumerate(data))


def make_pp(version, method, entries):
    header = b"[PPVER]\0" + pp_mask(struct.pack("<I", version)) if version else b""
    header += pp_mask(bytes((method,))) + pp_mask(struct.pack("<I", len(entries)))
    padding = bytes(20) if version else b""
    position = len(header) + len(entries) * (268 + len(padding))
    directory, payload = bytearray(), bytearray()
    for name, data in entries:
        directory += struct.pack("<260sII", name.encode("cp932"), len(data), position) + padding
        payload += data
        position += len(data)
    return header + pp_mask(directory) + payload


def create(root):
    from pc_archive_folder_ports import digest, dump, row

    stored0 = [("案内.txt", b"Plain Illusion record\r\n"),
               ("ending.txt", b"Archive verification tail\r\n")]
    stored2 = [("脚本/記録.txt", b"Scene record.\r\n"),
               ("日" * 128 + ".txt", bytes(range(32)) + b"Literal method-2 bytes.\r\n")]
    minimum = make_pp(0x6C, 0, stored0)
    signed = make_pp(0x70, 2, stored2)
    cases = []
    for key, name, body, entries, version, method in [
        ("pp-stored-0", "versioned.pp", minimum, stored0, 0x6C, 0),
        ("pp-stored-2", "stored.pp", signed, stored2, 0x70, 2),
    ]:
        relative = Path(key) / name
        path = root / "构造输入" / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(body)
        cases.append(dict(id=key, tag=TAG, owner=OWNER, sample="构造文件",
                          source=relative.as_posix(), sourceSha256=digest(body),
                          variant=f"[PPVER] 版本 0x{version:x}，原样载荷方法 {method}",
                          rows=[row(name, data) for name, data in entries]))

    unsigned = make_pp(0, 2, stored0)
    out_of_bounds = bytearray(minimum)
    first_offset = 17 + 264
    bad_offset = struct.pack("<I", len(minimum) + 1)
    mask = pp_mask(bytes(268))[264:268]
    out_of_bounds[first_offset:first_offset + 4] = bytes(a ^ b for a, b in zip(bad_offset, mask))
    zero_count = minimum[:13] + pp_mask(bytes(4)) + minimum[17:]
    invalid = [
        ("unsigned.pp", unsigned, "declines"),
        ("old-version.pp", make_pp(0x6B, 0, stored0), "declines"),
        ("zero-count.pp", zero_count, "declines"),
        ("outside-file.pp", out_of_bounds, "declines"),
        ("short-stamp.pp", minimum[:7], "rejects"),
        ("short-header.pp", minimum[:16], "rejects"),
        ("truncated.pp", minimum[:25], "rejects"),
        ("method-one.pp", make_pp(0x6C, 1, stored0), "outside-scope"),
        ("method-three.pp", make_pp(0x6C, 3, stored0), "outside-scope"),
        ("method-four.pp", make_pp(0x6C, 4, stored0), "outside-scope"),
        ("method-five.pp", make_pp(0x6C, 5, stored0), "declines"),
    ]
    negatives = root / "反例"
    negatives.mkdir(exist_ok=True)
    for name, body, _ in invalid:
        (negatives / name).write_bytes(body)
    dump(root / "构造样本期望.json", cases)
    dump(root / "反例期望.json", [
        dict(source=name, owner=OWNER, tag=TAG, original=policy) for name, _, policy in invalid
    ])


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("action", choices=("create", "baseline", "verify"))
    parser.add_argument("--library", type=Path, default=Path(__file__).resolve().parent)
    parser.add_argument("root", type=Path)
    parser.add_argument("output", type=Path, nargs="?")
    parser.add_argument("command", nargs="*")
    args = parser.parse_args()
    sys.path.insert(0, str(args.library))
    if args.action == "create":
        create(args.root)
        return

    from pc_archive_folder_ports import dump, read, verify

    verify(args.root, args.output, args.command, args.action == "baseline",
           implementation="IllusionPpArchive.cs")
    if args.action == "verify":
        report = args.output / "封包验收明细.json"
        results = read(report)
        for case in results:
            case["scope"] = "[PPVER] 0x6c 及以上的 CP932 目录和原样条目，仅含方法 0、2。"
            case["reference"] = "本机原版通过仅测试进程内的标题映射和空键打开构造文件，逐项核对原名与 SHA-256。"
        dump(report, results)


if __name__ == "__main__":
    main()
