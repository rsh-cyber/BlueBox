import gzip
import hashlib
import json
from pathlib import Path


def dump(value):
    return json.dumps(value, ensure_ascii=False, separators=(',', ':'), allow_nan=False)


def read_json(path):
    data = path.read_bytes()
    return json.loads(gzip.decompress(data) if path.suffix == '.gz' else data)


def digest(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream,'sha256').hexdigest()


def require(condition, message):
    if not condition:
        raise ValueError(str(message))


class Library:
    def __init__(self, db, workspace):
        self.db = db
        self.workspace = workspace
        self.sources = set()

    def source(self, path, purpose, *, embed=True):
        key = path.relative_to(self.workspace).as_posix()
        if key not in self.sources:
            data = path.read_bytes()
            packed = (data if path.suffix == '.gz' else gzip.compress(data,compresslevel=5,mtime=0)) if embed else None
            self.db.execute('INSERT INTO source_document VALUES(?,?,?,?,?)',
                            (key,hashlib.sha256(data).hexdigest(),len(data),purpose,packed))
            self.sources.add(key)
        return key

    def observation(self, family, title, kind, scope, detail, path, locator=''):
        source = self.source(path,'作品验收或分析记录')
        self.db.execute('INSERT INTO observation(family_id,title,kind,scope,detail,source,locator) VALUES(?,?,?,?,?,?,?)',
                        (family,title,kind,scope,dump(detail),source,locator))
