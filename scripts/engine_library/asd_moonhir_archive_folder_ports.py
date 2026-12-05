"""Check Spiel/KTool resource containers and Moonhir FPK0100."""

import argparse
from pathlib import Path
import struct

from pc_archive_folder_ports import digest, dump, read, row, verify
from pc_layer_archive_folder_ports import image_row, rgba_to_bgra

OWNERS = {
    "ASD/SPIEL": "ArcLegacy|GameRes.Formats.KApp.AsdAudioOpener",
    "ASD/KTOOL": "ArcLegacy|GameRes.Formats.KApp.AsdKToolOpener",
    "FPK/MOONHIR": "ArcFormats|GameRes.Formats.MoonhirGames.FpkOpener",
}
SCOPES = {
    "ASD/SPIEL": "ASD 格式 1 和 2，PCM 波形封装和原始 MP3 载荷。",
    "ASD/KTOOL": "ktool210 偏移表，PCM 原样及游程，RGB CGD 图像。",
    "FPK/MOONHIR": "FPK0100 的短名称目录、原始与 FBX 压缩载荷、原版登记密钥和加密条目尾长检查。",
}


def pack(fmt, *values):
    return struct.pack("<" + fmt, *values)


def wave(fmt, body):
    return b"RIFF" + pack("I", len(body) + 36) + b"WAVEfmt " + pack("I", 16) + fmt + b"data" + pack("I", len(body)) + body


def asd(marker, entries, sentinel):
    at = 16 + 4 * (len(entries) + 1)
    stops = [at]
    for part in entries:
        stops.append(stops[-1] + len(part))
    if sentinel:
        stops[-1] = 0xffffffff
    return marker + b"".join(pack("I", value) for value in stops) + b"".join(entries)


def ktool_entry(value, fmt, mode=0, kind=0xb713e4):
    body = value if mode == 0 else bytes((256 - len(value),)) + value + b"\0"
    return pack("IIHHI", len(value), 0, mode, 16, kind) + fmt + body


def fbx_sample():
    prefix = b"moon|"
    output = prefix * 3 + b"\r\n"
    command = bytes((0x19, len(prefix) - 2)) + prefix + struct.pack(">H", (len(prefix) - 1) << 5 | 6) + b"\0\r\n"
    return b"FBX\1" + bytes((0, 0, 0, 16)) + pack("II", len(command), len(output)) + command, output


def fpk_encrypted(data, password):
    raw = bytearray(data + bytes(-len(data) % 4) + pack("II", len(data), 0x1374))
    mask = 0xffffffff
    key1 = (password + len(raw) - 4) & mask
    key2 = password
    for i in range(len(raw) - 4, -1, -4):
        word, = struct.unpack_from("<I", raw, i)
        struct.pack_into("<I", raw, i, ((word ^ key2) + key1) & mask)
        key2 = (((key2 - word) & mask) >> 7) ^ ((key1 + key2) << 7 & mask)
        key1 = (key1 - 3) & mask
    return raw


def fpk(entries):
    table_at = 16
    offset = table_at + 24 * len(entries)
    table, source = bytearray(), bytearray()
    for name, encoded, password in entries:
        data = encoded if password is None else fpk_encrypted(encoded, password)
        table += pack("III12s", int(password is not None), offset, len(data), name.encode("cp932"))
        source += data
        offset += len(data)
    return b"FPK\0" + b"0100" + pack("II", table_at, len(entries)) + table + source


def create(root, mp3):
    cases = []

    def emit(key, tag, filename, variant, data, rows):
        path = root / "构造输入" / key / filename
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data)
        cases.append(dict(id=key, source=f"{key}/{filename}", owner=OWNERS[tag], tag=tag, sample="构造文件",
                          variant=variant, sourceSha256=digest(data), rows=rows))

    audio = "其他音频"
    pcm = pack("8h", 0, 900, -100, 299, -1010, 600, 2800, -300)
    fmt = pack("HHIIHH", 1, 1, 11025, 22050, 2, 16)
    wav = wave(fmt, pcm)
    block = pack("I4x", len(pcm)) + fmt + bytes(8) + pcm
    emit("spiel-pcm", "ASD/SPIEL", "spiel-voice.asd", "1 型 PCM",
         asd(b"\1" + bytes(15), [block], True),
         [row("spiel-voice#0000", wav, audio, extracted="spiel-voice#0000.wav")])
    block = pack("I12x", len(mp3)) + mp3
    emit("spiel-mp3", "ASD/SPIEL", "spiel-song.asd", "2 型 MP3",
         asd(b"\2" + bytes(15), [block], True),
         [row("spiel-song#0000", mp3, audio, extracted="spiel-song#0000.mp3")])

    raw = bytes((255, 7, 12, 43, 100, 39, 15, 104, 203, 21, 22, 66))
    image_header = pack("HHH10x", 2, 2, 24)
    picture = ktool_entry(raw, image_header, 0, kind=0x973768)
    rgba = b"".join(raw[i:i + 3] + b"\xff" for i in range(0, len(raw), 3))
    audio_entries = [ktool_entry(pcm, fmt, 0), ktool_entry(pcm, fmt, 1)]
    body = asd(b"ktool210" + pack("II", 3, 0), [*audio_entries, picture], False)
    rows = [row(f"ktool#000{i}", wav, audio, extracted=f"ktool#000{i}.wav") for i in range(2)]
    rows.append(image_row("ktool#0002", picture, rgba_to_bgra(rgba), 2, 2, output="ktool#0002.png"))
    emit("ktool", "ASD/KTOOL", "ktool.asd", "原样/RLE 音频和 RGB 图像", body, rows)

    fbx, payload = fbx_sample()
    plain = b"Moonhir raw record\r\n"
    emit("fpk-plain", "FPK/MOONHIR", "plain.fpk", "明文和 FBX 回引",
         fpk([("note.txt", plain, None), ("game.txt", fbx, None)]),
         [row("note.txt", plain), row("game.txt", payload)])
    emit("fpk-keyed", "FPK/MOONHIR", "keyed.fpk", "原版登记密钥，倒序字变换和 FBX",
         fpk([("note.txt", plain, 0x0527cc63), ("game.txt", fbx, 0x0527cc63)]),
         [row("note.txt", plain), row("game.txt", payload)])

    negatives = root / "反例"
    negatives.mkdir(parents=True, exist_ok=True)
    (negatives / "bad.asd").write_bytes(b"\1" + bytes(15) + pack("II", 250, 0xffffffff))
    (negatives / "bad.fpk").write_bytes(b"FPK\0" + b"0100" + pack("II", 0x10000, 1))
    dump(root / "构造样本期望.json", cases)
    dump(root / "反例期望.json", [{"source": "bad.asd"}, {"source": "bad.fpk"}])


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("action", choices=["create", "verify", "baseline"])
    parser.add_argument("root", type=Path)
    parser.add_argument("output", nargs="?", type=Path)
    parser.add_argument("command", nargs="*")
    args = parser.parse_args()
    if args.action == "create":
        create(args.root, args.output.read_bytes())
    else:
        verify(args.root, args.output, args.command, args.action == "baseline",
               implementation="AsdAndMoonhirArchives.cs")
        report = args.output / "封包验收明细.json"
        if report.exists():
            rows = read(report)
            for case in rows:
                case["scope"] = SCOPES[case["tag"]]
            dump(report, rows)
