"""Verify the standard SQLite sidecar and DAT/IGS payloads through BlueBox."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import sqlite3
import subprocess


OWNER = "ArcExtra|GameRes.Formats.CellWorks.IgsDatOpener"
SCOPE = ("自包含的未加密 SQLite 索引与同目录 DAT，按封包基名、archiveID 和 AES 首段校验确认目录。"
         "验收覆盖 UTF-8 路径、反斜杠、256 字节边界和后接明文，单条目上限为 128 MiB。"
         "带活动 WAL 或回滚日志的索引会被跳过。SEE 加密索引待验证。")
REFERENCE = ("按原版已发布的 SQL 布局独立查询明文目录。两项 256/351 字节载荷与已安装 GARbro "
             "OpenEntry 逐字节一致。18 字节条目在原版关闭解密流时触发填充异常，使用原版 CreateKey 与完整 AES "
             "首块复核。原版 TryOpen 在所用环境因缺少 SQLite SEE 许可而中止。")


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def lines(path):
    return [json.loads(line) for line in path.read_text(encoding="utf-8-sig").splitlines() if line]


def dump(path, value):
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2), encoding="utf-8")


def checksum(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest().upper()


def normal(name):
    return name.replace("\\", "/")


def verify(root, result, binary, red=False):
    result.mkdir(exist_ok=True, parents=True)
    env = os.environ.copy()
    appdata = Path(env.get("BLUEBOX_FIXTURE_APPDATA", str(result / "appdata")))
    appdata.mkdir(exist_ok=True, parents=True)
    env.update(APPDATA=str(appdata.resolve()), LOCALAPPDATA=str(appdata.resolve()))

    def run(*args):
        subprocess.run([str(binary.resolve()), *map(str, args)], env=env, check=True, timeout=120)

    def scan(case, source_root):
        source = root / source_root / case["source"]
        report = result / (case["id"] + "-scan.json")
        run("--scan", source.parent.resolve(), "--report", report.resolve(), "--rules-only")
        document = read(report)
        assert Path(document["selectedFolder"]).resolve() == source.parent.resolve(), case
        return {row["reader"] for row in document["readerTrials"]
                if normal(row["source"]) == source.name and row["reason"] == "accepted"}

    positives = read(root / "构造样本期望.json")
    if red:
        assert positives and all(OWNER not in scan(case, "构造输入") for case in positives)
        print(f"Baseline lacked DAT/IGS for {len(positives)} positive archives")
        return

    reference = {case["source"]: case for case in read(root / "原版构造样本.json")}
    verified, folders, rejected = [], [], []
    for case in positives:
        source = root / "构造输入" / case["source"]
        index = root / "构造输入" / case["database"]
        assert checksum(source) == case["sourceSha256"] and checksum(index) == case["databaseSha256"], case
        with sqlite3.connect(index.resolve().as_uri() + "?mode=ro", uri=True) as db:
            directory = db.execute("SELECT id FROM archives WHERE name=?", (source.stem,)).fetchone()
            rows = db.execute("SELECT filepath,offset,size FROM file_infos WHERE archiveID=?", directory).fetchall()
        expected = {(row["name"], row["offset"], row["length"]) for row in case["rows"]}
        assert len(rows) == len(expected) and set(rows) == expected, (case, rows)
        assert scan(case, "构造输入") == {OWNER}, case
        oracle = reference[case["source"]]
        assert oracle["owner"] == case["owner"] == OWNER and oracle["tag"] == case["tag"], oracle
        references = {normal(row["name"]): row for row in oracle["rows"]}
        assert len(references) == len(expected)

        project = result / case["id"]
        run("--extract", source.parent.resolve(), "--output", project.resolve(), "--rules-only", "--no-compose")
        assets = lines(project / "assets.jsonl")
        assert len(assets) == len(expected) and all(normal(row["package"]) == source.name for row in assets), assets
        summary = read(project / "运行结果.json")
        assert summary["mainPackages"] == 1 and summary["unreadablePackages"] == summary["unexportedEntries"] == 0, summary
        organized = {row["id"]: row for row in lines(project / "整理结果/资源清单.jsonl")}
        by_name = {normal(row["originalName"]): row for row in assets}
        modes = {}
        for row in case["rows"]:
            name = normal(row["name"])
            asset, original = by_name[name], references[name]
            assert not asset["error"] and asset["state"] == "已导出" and asset["category"] == row["category"], asset
            assert asset["offset"] == row["offset"] and asset["decodedSize"] == row["length"] == original["length"], asset
            assert asset["storedSize"] == 272 + max(0, row["length"] - 256), asset
            assert checksum(Path(asset["rawPath"])) == asset["sha256"] == row["sha256"] == original["sha256"], asset
            assert checksum(project / "整理结果" / organized[asset["id"]]["output"]) == row["sha256"], asset
            modes[name] = original["referenceMode"]
        assert sum(mode == "original-open-entry" for mode in modes.values()) >= 2, modes
        document = read(project / "bluebox.project.json")
        recorded = {Path(name).resolve(): digest for name, digest in document["sourceFingerprints"].items()}
        assert recorded[index.resolve()] == checksum(index) == case["databaseSha256"], index
        dependencies = {Path(name).resolve(): [Path(file).resolve() for file in files]
                        for name, files in document["archiveCompanions"].items()}
        assert dependencies[source.resolve()] == [index.resolve()], dependencies
        for name, expected in case.get("unrelatedDatabases", {}).items():
            sibling = index.with_name(name)
            assert checksum(sibling) == expected and sibling.resolve() not in recorded, sibling

        verified.append({**case, "source": "构造输入/" + case["source"], "entries": len(assets), "scope": SCOPE,
                         "implementation": "IgsArchives.cs", "referenceMode": "original-payload", "reference": REFERENCE,
                         "originalArchiveOpen": oracle["originalArchiveOpen"],
                         "originalAssemblySha256": oracle["originalAssemblySha256"], "entryReferences": modes})
        folders.append(dict(key=case["id"], reader=OWNER, folder=str(source.parent.resolve()), reference=str(project.resolve())))

    for case in read(root / "反例期望.json"):
        directory = (root / "反例" / case["source"]).parent
        before = {file.name: checksum(file) for file in directory.iterdir() if file.is_file()}
        accepted = scan(case, "反例")
        assert OWNER not in accepted, (case, accepted)
        assert before == {file.name: checksum(file) for file in directory.iterdir() if file.is_file()}, case
        rejected.append({**case, "accepted": sorted(accepted)})
    dump(result / "封包验收明细.json", verified)
    dump(result / "窗口输入.json", folders)
    dump(result / "反例核验.json", rejected)
    print(f"DAT/IGS verified {len(verified)} archives, {sum(row['entries'] for row in verified)} entries, {len(rejected)} negative cases")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("command", choices=("verify", "red"))
    parser.add_argument("fixtures", type=Path)
    parser.add_argument("result", type=Path)
    parser.add_argument("binary", type=Path)
    args = parser.parse_args()
    verify(args.fixtures.resolve(), args.result.resolve(), args.binary, args.command == "red")
