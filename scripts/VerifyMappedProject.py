"""Read-only independent acceptance audit for a BlueBox XP3 / ProjectDir extraction.

Usage: python VerifyMappedProject.py SOURCE PROJECT --report REPORT.json
Exit 0 for full coverage, 2 for verified but partial coverage, 1 for an integrity error.
Omitting --report runs the same audit without writing any file.
"""
import argparse
from collections import Counter, defaultdict
from dataclasses import dataclass
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path, PureWindowsPath
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import zlib


SIGNATURE = bytes.fromhex("5850330d0a200a1a8b6701")
NOTICE_SHA = "b91727af7ccf74f8708b00cfe660fc692ea579301c1154761cec3e9404bb7c33"
TEMP_NAME = re.compile(r"KrkrzTempWorker_[0-9a-f]+\.xp3\Z", re.I)
INDEX_LIMIT = 64 << 20
BLOCK = 1 << 20


def require(condition, message):
    if not condition:
        raise ValueError(message)


def key(value):
    return value.replace("\\", "/").casefold()


def under(root, name, *, relative=False):
    require(isinstance(name, str) and name, "路径为空")
    windows = PureWindowsPath(name)
    if relative:
        require(not windows.anchor and ".." not in windows.parts, f"预期相对路径：{name}")
    path = (root / Path(*windows.parts)).resolve()
    require(path != root and path.is_relative_to(root), f"路径越出 {root}：{name}")
    return path


def read_json(path):
    with path.open(encoding="utf-8-sig") as f:
        return json.load(f)


def rows(path):
    with path.open(encoding="utf-8-sig") as f:
        for number, line in enumerate(f, 1):
            if line.strip():
                try:
                    yield json.loads(line)
                except ValueError as e:
                    raise ValueError(f"{path} 第 {number} 行：{e}") from e


def digest(path):
    sha = hashlib.sha256()
    adler = 1
    size = 0
    with path.open("rb") as f:
        while block := f.read(BLOCK):
            sha.update(block)
            adler = zlib.adler32(block, adler)
            size += len(block)
    return size, adler, sha.hexdigest()


def exact(f, n):
    data = f.read(n)
    require(len(data) == n, "XP3 索引或分段截断")
    return data


def chunks(data):
    pos = 0
    while pos < len(data):
        require(pos + 12 <= len(data), "XP3 区块头截断")
        tag, size = struct.unpack_from("<4sQ", data, pos)
        pos += 12
        require(size <= len(data) - pos, "XP3 区块越出索引")
        yield tag, data[pos:pos + size]
        pos += size


def wide(blob, count_offset):
    require(count_offset + 2 <= len(blob), "XP3 名称缺少长度")
    units, = struct.unpack_from("<H", blob, count_offset)
    end = count_offset + 2 + units * 2
    require(0 < units <= 4096 and end <= len(blob), "XP3 名称长度错误")
    text = blob[count_offset + 2:end].decode("utf-16-le")
    require("\0" not in text, "XP3 名称含 NUL")
    return text, end


@dataclass(frozen=True)
class Entry:
    stored: str
    name: str
    adler: int
    length: int
    mapped: bool


def source_index(path):
    maps, files, notices, entries = {}, [], [], []
    ascii_fold = str.maketrans("ABCDEFGHIJKLMNOPQRSTUVWXYZ", "abcdefghijklmnopqrstuvwxyz")
    remaining = INDEX_LIMIT
    with path.open("rb") as f:
        size = os.fstat(f.fileno()).st_size
        require(exact(f, 11) == SIGNATURE, "XP3 签名不符")
        visited = set()
        while True:
            offset, = struct.unpack("<Q", exact(f, 8))
            require(19 <= offset < size and offset not in visited and len(visited) < 128, "XP3 续索引地址无效")
            visited.add(offset)
            f.seek(offset)
            flag = exact(f, 1)[0]
            require(flag & ~0x81 == 0, "XP3 索引标记未知")
            packed, = struct.unpack("<Q", exact(f, 8))
            plain = struct.unpack("<Q", exact(f, 8))[0] if flag & 1 else packed
            require(plain <= remaining and packed <= INDEX_LIMIT and packed <= size - f.tell(), "XP3 索引越界")
            remaining -= plain
            index = exact(f, packed)
            if flag & 1:
                decoder = zlib.decompressobj()
                index = decoder.decompress(index, plain + 1)
                require(decoder.eof and not decoder.unused_data and len(index) == plain, "XP3 索引解压长度或结尾错误")
            for tag, record in chunks(index):
                if tag == b"hnfn":
                    name, end = wide(record, 4)
                    require(record[end:] in (b"", b"\0\0"), "hnfn 名称尾部错误")
                    adler, = struct.unpack_from("<I", record)
                    name_hash = hashlib.md5(name.translate(ascii_fold).encode("utf-16-le")).hexdigest()
                    item = (name.replace("\\", "/"), adler)
                    require(name_hash not in maps or maps[name_hash] == item, "hnfn 名称哈希冲突")
                    maps[name_hash] = item
                if tag != b"File":
                    continue
                fields = {}
                for kind, field in chunks(record):
                    if kind in (b"info", b"segm", b"adlr"):
                        require(kind not in fields, "XP3 File 字段重复")
                        fields[kind] = field
                info, segm, adlr = fields[b"info"], fields[b"segm"], fields[b"adlr"]
                require(len(info) >= 22 and len(segm) % 28 == 0 and len(adlr) == 4, "XP3 File 字段长度错误")
                flags, length, stored = struct.unpack_from("<IQQ", info)
                require(not flags & 0x7fffffff, "XP3 File 标记未知")
                name, _ = wide(info, 20)
                segments = tuple(struct.iter_unpack("<IQQQ", segm))
                for mode, pos, sz, arc in segments:
                    require(mode in (0, 1) and pos <= size and arc <= size - pos and (mode or sz == arc), "XP3 分段越界")
                files.append((name.replace("\\", "/"), struct.unpack("<I", adlr)[0], length, stored, segments))
            if not flag & 128:
                break
        for stored_name, adler, length, packed, segments in files:
            hashed = bool(maps and re.fullmatch(r"[A-Fa-f0-9]{32}", stored_name))
            name, bound = maps[stored_name.lower()] if hashed else (stored_name, adler)
            require(bound == adler, f"hnfn 记录与 File.adlr 不符：{name}")
            if (name.startswith("$$$ This is a protected archive.") and adler == 0x689792e4
                    and length == packed == 910 and len(segments) == 1 and segments[0][0] == 0
                    and segments[0][2:] == (157, 157)):
                f.seek(segments[0][1])
                require(hashlib.sha256(exact(f, 157)).hexdigest() == NOTICE_SHA, "XP3 提示占位与已知内容不符")
                notices.append(stored_name)
                continue
            require(sum(x[2] for x in segments) == length and sum(x[3] for x in segments) == packed,
                    f"XP3 分段总长错误：{name}")
            entries.append(Entry(stored_name, name, adler, length, hashed))
    return entries, notices


def video_check(path, ffprobe, ffmpeg):
    require(ffprobe and ffmpeg, "未找到 ffprobe 或 ffmpeg，无法验证视频")
    common = ["-v", "error", "-protocol_whitelist", "file,pipe"]
    def run(command):
        process = subprocess.run(command, capture_output=True, timeout=900, check=False)
        require(process.returncode == 0, process.stderr.decode("utf-8", "replace")[:1000])
        return process.stdout
    payload = json.loads(run([ffprobe, *common, "-show_format", "-show_streams", "-of", "json", str(path)]))
    streams = payload["streams"]
    require("mp4" in payload["format"]["format_name"].split(",") and
            any(s.get("codec_type") == "video" for s in streams), "MP4 缺少视频轨或容器不符")
    run([ffmpeg, "-nostdin", "-xerror", "-err_detect", "explode", *common, "-i", str(path),
         "-map", "0:v", "-map", "0:a?", "-f", "null", "-"])
    return {"streams": [s.get("codec_type", "") + "/" + s.get("codec_name", "") for s in streams],
            "seconds": payload["format"].get("duration"), "fullDecode": True}



def organized_files(root, project, catalog, manifest, raw_digests, evidence, expect):
    checked, owners, categories = {}, {}, Counter()
    proofs = {key(row["id"]): row for row in evidence}
    for aid, entry in catalog.items():
        try:
            asset = manifest[aid]
            raw = under(project, asset["rawPath"])
            reference = under(project, asset.get("videoMp4") or asset.get("previewPath") or asset["rawPath"])
            source = under(project, entry["source"], relative=True)
            require(source == reference, "整理清单的来源与原始资源或预览路径不符")
            if source == raw:
                original = raw_digests[aid]
            else:
                original = digest(source)
                expected_hash = asset.get("videoSha256") or asset.get("previewSha256")
                require(expected_hash and expected_hash.lower() == original[2], "转换来源的 SHA-256 未匹配")
                if asset.get("previewByteLength"):
                    require(asset["previewByteLength"] == original[0], "预览长度不符")
            out = entry.get("output")
            require(out, "未记录整理文件")
            path = under(root, out, relative=True)
            require(path not in owners, "整理文件已被另一条资源占用：" + str(owners.get(path, "")))
            owners[path] = aid
            result = digest(path)
            require(result == original, "整理后的字节与对应原件或预览不同")
            checked[aid] = result
            categories[entry.get("category", "")] += 1
            if aid in proofs:
                proofs[aid].update(organizedOutput=out, organizedSha256=result[2])
        except (ValueError, OSError, KeyError) as e:
            expect(False, f"{aid} 整理：{e}")
    return checked, categories


def expected_text_role(row):
    path = PureWindowsPath(row["sourceScript"].casefold())
    if path.suffix == ".ks":
        if "sysscn" in path.parts or path.name == "sysmenu.ks":
            return "界面文案"
        if (path.name == "dummy.ks" or path.name.startswith("dummy_") or
                path.name == "moviemode.ks" and re.search(r"dummy|ダミー", row["original"], re.I)):
            return "测试文案"
    return "文案"


def text_export(root, lines, expect):
    generated = read_json(root / ".generated.json")
    active = {under(root, k, relative=True): v.lower() for k, v in generated.items()}
    recovered, grouped, files = set(), Counter(), Counter()
    for folder in ("文案", "界面文案", "测试文案"):
        for path in (root / folder).rglob("*.txt"):
            path = under(root, path.relative_to(root).as_posix(), relative=True)
            ids = []
            with path.open(encoding="utf-8-sig") as f:
                for line in f:
                    if not line.startswith("["): continue
                    rid, sep, _ = line[1:].partition("] ")
                    if sep and rid in lines: ids.append(rid)
            if path not in active:
                if ids:
                    expect(False, "未列入当前整理清单的旧文案仍含有效段落：" + str(path.relative_to(root)))
                continue
            files[folder] += 1
            expect(digest(path)[2] == active[path], "整理后的分场文案 SHA-256 不符：" + str(path))
            for rid in ids:
                if rid in recovered:
                    expect(False, "分场文案多次收录同一段：" + rid)
                recovered.add(rid)
                grouped[folder] += 1
                expect(folder == expected_text_role(lines[rid]), "分场文案所在分类不正确：" + rid)
    for path in active:
        if path.suffix.casefold() == ".txt" and not path.is_file():
            expect(False, "已登记的分场文案文件缺失：" + str(path))
    expect(lines.keys() == recovered, f"分场文本仅包含 {len(recovered)}/{len(lines)} 个唯一段落")
    return {"verifiedRows": len(recovered), "rowsByFolder": dict(grouped), "filesByFolder": dict(files)}


def audit(source, project, ffprobe, ffmpeg):
    doc = read_json(project / "bluebox.project.json")
    require(Path(doc["sourceRoot"]).resolve() == source, "项目 sourceRoot 与指定来源目录不匹配")
    issues, packages, temporary, evidence = [], {}, [], []
    expected, matched, seen = defaultdict(list), defaultdict(set), set()
    all_entries = {}
    def expect(ok, message):
        if not ok: issues.append(message)
        return ok

    for path in sorted(source.glob("*.xp3")):
        if TEMP_NAME.fullmatch(path.name):
            size, _, sha = digest(path)
            temporary.append({"name": path.name, "size": size, "sha256": sha})
            continue
        name = key(path.name)
        entries, notices = source_index(path)
        packages[name] = {"source": path.name, "entries": len(entries), "noticePlaceholders": len(notices)}
        all_entries[name] = entries
        for entry in entries:
            expected[name, key(entry.name)].append(entry)
    require(packages, "来源中未发现主体 XP3")
    originals = {key(f.relative_to(source).as_posix()): f for f in (source / "ProjectDir").rglob("*.scn")}
    loose_seen = set()
    manifest = {}
    asset_paths = {}
    fp_by_id = {}
    assets_file = project / "assets.jsonl"
    media = []
    for asset in rows(assets_file):
        asset_id = key(asset["id"])
        if not expect(asset_id not in seen, "项目重复资源 ID：" + asset_id): continue
        seen.add(asset_id)
        manifest[asset_id] = asset
        try:
            path = under(project, asset["rawPath"])
            size, adler, sha = digest(path)
            fp_by_id[asset_id] = (size, adler, sha)
            expect(path not in asset_paths, "导出路径被多项资源复用：" + str(path))
            asset_paths[path] = asset_id
            expect(size == asset["decodedSize"], "项目解码长度不符：" + asset_id)
            expect(sha == asset["sha256"].lower(), "项目 SHA-256 不符：" + asset_id)
            item = {"id": asset["id"], "length": size, "sha256": sha, "adler32": f"{adler:08x}"}
            if asset.get("isLooseScenario"):
                require(asset_id in originals, "外置剧本找不到同路径原件：" + asset_id)
                original = digest(originals[asset_id])
                expect((size, adler, sha) == original, "外置剧本与原件不同：" + asset_id)
                loose_seen.add(asset_id)
                item["sourceSha256"] = original[2]
            else:
                package = key(asset["package"])
                name = key(asset["name"])
                fancy = re.fullmatch(r"__xp3_mapped__/([a-f0-9]{32})/(.+)", name)
                variants = expected.get((package, fancy[2] if fancy else name), [])
                hits = [e for e in variants if e.adler == adler and e.length == size and
                        (not fancy or e.stored.casefold() == fancy[1])]
                require(len(hits) == 1, "文件名、原始校验和和长度没有唯一的源条目：" + asset_id)
                hit = hits[0]
                expect(hit not in matched[package], "多个导出指向同一个源条目：" + asset_id)
                matched[package].add(hit)
                item.update(sourceName=hit.name, sourceStoredName=hit.stored, sourceAdler32=f"{hit.adler:08x}")
            evidence.append(item)
        except (ValueError, OSError, KeyError) as e:
            issues.append(f"{asset_id}：{e}")
        if asset.get("kind") == "video" or asset.get("videoMp4"): media.append(asset)
    expect(doc["assetCount"] == len(seen), "项目 assetCount 与实际资源行数不符")
    expect(loose_seen == originals.keys(), "来源中还有未逐字节核对的外置场景：" + ", ".join(sorted(originals.keys() - loose_seen)))

    coverage = {key(c["source"]): c for c in doc.get("packageCoverage", []) if not c.get("temporary")}
    for name, details in packages.items():
        missing = [e for e in all_entries[name] if e not in matched[name]]
        details.update(verified=len(matched[name]), missing=len(missing),
                       missingByExtension=dict(Counter(Path(e.name).suffix.lower() or "(none)" for e in missing)),
                       missingSourceNames=[e.name for e in missing])
        row = coverage.get(name, {})
        expect(row.get("directoryEntries") == details["entries"] and row.get("exported") == len(matched[name])
               and row.get("unexported") == len(missing) and row.get("placeholderEntries") == details["noticePlaceholders"],
               "软件的封包覆盖计数与独立核对不符：" + name)
    expect(coverage.keys() == packages.keys(), "项目与来源的主体封包集合不同")

    organized = project / "整理结果"
    catalog = {}
    for row in rows(organized / "资源清单.jsonl"):
        asset_id = key(row["id"])
        expect(asset_id not in catalog, "整理清单重复：" + asset_id)
        catalog[asset_id] = row
    expect(catalog.keys() == manifest.keys(), "整理清单与原始资源 ID 集合不符")
    organized_digests, organized_counts = organized_files(organized, project, catalog, manifest, fp_by_id, evidence, expect)
    summary = read_json(organized / "整理报告.json")
    expect(summary.get("assets") == len(organized_digests), "整理报告的资源数与独立核对不符")
    expect(summary.get("categories", {}) == dict(organized_counts), "整理报告的分类计数与独立核对不符")
    for issue in summary.get("issues", []): expect(False, "整理报告已有异常：" + issue)

    raw_dialogue = project / "文本" / "台词与原语音.jsonl"
    expect(digest(raw_dialogue)[2] == doc["dialogueHash"].lower(), "台词清单与项目登记 SHA-256 不符")
    lines, kinds, roles = {}, Counter(), Counter()
    for row in rows(raw_dialogue):
        rid = row["id"]
        expect(rid not in lines, "台词 ID 重复：" + rid)
        lines[rid] = row
        kinds[row["kind"]] += 1
        role = expected_text_role(row)
        roles[role] += 1
        selected = {"system-text": "界面文案", "test-text": "测试文案"}.get(row["kind"], "文案")
        expect(selected == role, "工程文本类别与脚本来源不符：" + rid)
        if row["sourceScript"].casefold().endswith(".ks"):
            expect(not (row["original"] == "\\" and row.get("rawText", "").rstrip().endswith("]\\")),
                   "KAG 控制行尾的反斜线被当作可读文案：" + rid)
    split_text = text_export(organized, lines, expect)
    expect(roles == Counter(split_text["rowsByFolder"]), "原始来源分类与分场文案分类数量不一致")
    expect(summary.get("dialogue") == len(lines), "整理报告的文案总行数错误")
    expect(len(lines) == doc["dialogueCount"], "原始台词段数与工程登记不符")
    voice_ids = {key(name + "/" + e.name) for name, entries in all_entries.items() for e in entries
                 if Path(e.name).suffix.lower() in {".ogg", ".oga", ".opus", ".wav", ".mp3", ".flac", ".m4a", ".wma"}}
    counters = Counter()
    seen_lines, checked_audio = set(), set()
    for row in rows(organized / "文案" / "文案与配音.jsonl"):
        rid = row["id"]
        try:
            require(rid in lines and rid not in seen_lines, "整理后多出或重复的台词")
            raw = lines[rid]
            seen_lines.add(rid)
            for field in ("original", "speaker", "sourceScript", "scriptOffset", "voiceStatus", "voiceName", "indexedVoiceEntries"):
                expect(row.get(field) == raw.get(field), "整理前后台词字段发生改变：" + rid + " / " + field)
            refs = [key(x) for x in raw.get("indexedVoiceEntries", [])]
            expect(all(v in voice_ids for v in refs), "台词引用不存在于源 XP3 音频目录：" + rid)
            if refs: counters["rowsWithIndexedVoice"] += 1
            counters["indexedVoiceReferences"] += len(refs)
            paths = raw.get("voicePaths", [])
            if paths: counters["playableRows"] += 1
            counters["playableReferences"] += len(paths)
            expected_outputs = []
            for audio in paths:
                raw_path = under(project, audio)
                aid = asset_paths[raw_path]
                require(manifest[aid]["kind"] == "audio", "台词路径没有指向音频资源")
                if refs: expect(aid in refs, "可播放配音和源目录语音指向不同 ID：" + rid)
                out = catalog[aid]["output"]
                require(out, "配音没有整理后的目标")
                expected_outputs.append(key(out))
                checked_audio.add(aid)
                expect(organized_digests.get(aid) == fp_by_id[aid], "整理后的配音与原始导出字节不同：" + aid)
            expect([key(x) for x in row.get("voice", [])] == expected_outputs, "整理台词引用的语音路径或顺序不符：" + rid)
        except (ValueError, OSError, KeyError) as e:
            issues.append(f"{rid}：{e}")
    expect(lines.keys() == seen_lines, "两份台词清单的 ID 集合不同")
    expect(counters["playableRows"] == doc.get("voiceLinks") and counters["rowsWithIndexedVoice"] == doc.get("indexedVoiceLinks"),
           "工程配音段数与实际文案配音行数不符")
    counters.update(rows=len(lines), storyRows=roles["文案"], systemRows=roles["界面文案"], testRows=roles["测试文案"],
                    auxiliaryRows=roles["界面文案"] + roles["测试文案"], distinctOrganizedAudioFiles=len(checked_audio))

    videos = []
    for asset in media:
        package_id = key(asset["id"])
        video = {"asset": asset["id"]}
        videos.append(video)
        if not asset.get("videoMp4"):
            video["pending"] = asset.get("videoIssue") or "未生成 MP4"
            continue
        try:
            path = under(project, asset["videoMp4"])
            size, _, sha = digest(path)
            require(sha == asset["videoSha256"].lower(), "MP4 与登记 SHA-256 不符")
            og = under(organized, catalog[package_id]["output"], relative=True)
            require(organized_digests[package_id][2] == sha, "整理后的影片与导出 MP4 不同")
            video.update(bytes=size, sha256=sha, **video_check(og, ffprobe, ffmpeg))
        except (OSError, ValueError, KeyError, subprocess.SubprocessError) as e:
            issues.append(f"{package_id} MP4：{e}")

    missing = sum(p["missing"] for p in packages.values())
    complete = missing == 0 and all("pending" not in v for v in videos)
    status = "integrity-error" if issues else "complete" if complete else "partial"
    return {"checkedUtc": datetime.now(timezone.utc).isoformat(), "source": str(source), "project": str(project),
            "sourceVersion": doc.get("appVersion"), "result": status, "integrityPassed": not issues,
            "allSourceEntriesExported": missing == 0, "sourceEntries": sum(p["entries"] for p in packages.values()),
            "verifiedArchiveAssets": sum(p["verified"] for p in packages.values()), "missingArchiveAssets": missing,
            "looseScenarios": len(loose_seen), "manifestAssets": len(seen), "hashedRawFiles": len(fp_by_id),
            "organized": {"expected": len(manifest), "verifiedFiles": len(organized_digests), "byCategory": dict(organized_counts)},
            "packages": packages, "excludedEngineWorkerFiles": temporary,
            "dialogue": {**counters, "kindCounts": dict(kinds), "textFiles": split_text},
            "videos": videos, "issues": issues, "verifiedFiles": evidence}


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("source", type=Path)
    p.add_argument("project", type=Path)
    p.add_argument("--report", type=Path)
    p.add_argument("--ffprobe", default=shutil.which("ffprobe"))
    p.add_argument("--ffmpeg", default=shutil.which("ffmpeg"))
    opts = p.parse_args()
    source, project = opts.source.resolve(), opts.project.resolve()
    if opts.report:
        target = opts.report.resolve()
        require(not target.is_relative_to(source) and not target.is_relative_to(project),
                "报告需要保存在源目录和待验收项目之外")
    try:
        report = audit(source, project, opts.ffprobe, opts.ffmpeg)
    except (OSError, ValueError, KeyError, struct.error, zlib.error) as e:
        report = {"result": "integrity-error", "integrityPassed": False, "issues": [str(e)]}
    if opts.report:
        target.parent.mkdir(parents=True, exist_ok=True)
        with tempfile.NamedTemporaryFile("w", dir=target.parent, encoding="utf-8", delete=False) as f:
            temporary = Path(f.name)
            try:
                json.dump(report, f, ensure_ascii=False, indent=2)
                f.write("\n")
            except BaseException:
                f.close()
                temporary.unlink(missing_ok=True)
                raise
        try:
            os.replace(temporary, target)
        finally:
            temporary.unlink(missing_ok=True)
    summary = {k: v for k, v in report.items() if k not in {"verifiedFiles", "packages", "excludedEngineWorkerFiles", "issues"}}
    summary["issues"] = report["issues"][:12]
    print(json.dumps(summary, ensure_ascii=False, indent=2))
    return {"complete": 0, "partial": 2, "integrity-error": 1}[report["result"]]


if __name__ == "__main__":
    sys.exit(main())
