"""Verify folder dispatch, original input, organized output and decoded sound for each port."""
from pathlib import Path
import argparse, concurrent.futures, hashlib, json, subprocess
def read(p):return json.loads(p.read_text(encoding='utf-8-sig'))
def lines(p):return [json.loads(x) for x in p.read_text(encoding='utf-8-sig').splitlines() if x.strip()]
def dump(p,data):p.write_text(json.dumps(data,ensure_ascii=False,indent=2),encoding='utf8')
def digest(p):return hashlib.sha256(p.read_bytes()).hexdigest()
def run(*args):
    result=subprocess.run([str(x) for x in args],capture_output=True,timeout=120)
    if result.returncode:raise RuntimeError((args,result.returncode,result.stderr[-400:]))
def playback(ff,path):
    r=subprocess.run([str(ff),'-nostdin','-hide_banner','-v','error','-xerror','-i',str(path),'-map','0:a:0','-c:a','pcm_s16le','-f','s16le','pipe:1'],capture_output=True,timeout=30)
    assert r.returncode==0 and len(r.stdout)>0,(path,r.stderr)
    return dict(pcmBytes=len(r.stdout),pcmSha256=hashlib.sha256(r.stdout).hexdigest())
SCOPES={
    'WAV':'RIFF PCM 及编码号 0x55 的 MP3 载荷；保留原始 WAVE。其他编码待核。',
    'MP3':'按完整 MPEG Layer III 帧边界检验，包括经验证的 AIR Info 索引帧长度变体。',
    'PCM':'Circus XPCM 的模式 0（PCM）及 5（Vorbis）。模式 1 和 3 待移植。',
    'KWF':'KWF0 方法 3 的 PCM。',
    'P16':'按 .p16 扩展名、非零偶数字节读取为 44.1 kHz 单声道 16 位 PCM。无自描述头，声音语义仍需同作证据。',
    'AOG':'AoiOgg 在 44 或 56 字节处起始的 Vorbis 流，后者有 Decode 标识。',
}
def verify(root,runroot,cmd,ff,execute=True):
    cases=read(root/'本轮样本.json')
    references={x['id']:x for x in read(root/'原版音频对照.json')}
    runroot.mkdir(exist_ok=True,parents=True)
    if execute:
        def select(c):
            key=c['id'];src=root/c['selected'] if 'selected' in c else (root/c['source']).parent
            run(*cmd,'--scan',src,'--report',runroot/(key+'.json'),'--rules-only')
            run(*cmd,'--extract',src,'--output',runroot/key,'--rules-only','--no-compose')
        with concurrent.futures.ThreadPoolExecutor(max_workers=3) as executor:
            list(executor.map(select,cases+[dict(id='mixed',source='混合封包/audio.zip')]))
    negative=runroot/'反例扫描.json'
    run(*cmd,'--scan',root/'反例','--report',negative,'--rules-only')
    run(*cmd,'--extract',root/'反例','--output',runroot/'反例项目','--rules-only','--no-compose')
    assert not lines(runroot/'反例项目/assets.jsonl')
    rejected=read(runroot/'反例项目/运行结果.json')
    assert rejected['assets']==0
    mixed=runroot/'mixed'
    mixed_assets={Path(a['name']).stem:a for a in lines(mixed/'assets.jsonl')}
    assert len(mixed_assets)==len(cases)
    mixed_org={r['id']:r for r in lines(mixed/'整理结果/资源清单.jsonl')}
    assert not read(mixed/'整理结果/整理报告.json').get('issues')
    rows=[]
    for c in cases:
        key=c['id']; tag=c['tag'];project=runroot/key;source=root/c['source'];expect=root/c['expected']
        assert digest(source)==c['sourceSha256'] and digest(expect)==c['outputSha256']
        scan=read(runroot/(key+'.json'))
        assert Path(scan['selectedFolder']).resolve()==(root/c['selected']).resolve()
        assert any(t['reader']==c['owner'] and Path(t['source'])==source.relative_to(root/c['selected']) and t['result']=='header-read' and t['reason']=='accepted' for t in scan['readerTrials']),(key,'dispatch')
        result=read(project/'运行结果.json')
        assert result['assets']==1 and result['unreadablePackages']==result['unexportedEntries']==0,(key,result)
        assert not read(project/'整理结果/整理报告.json').get('issues')
        a,=lines(project/'assets.jsonl');org,=lines(project/'整理结果/资源清单.jsonl')
        for asset,manifest,base in [(a,org,project),(mixed_assets[key],mixed_org[mixed_assets[key]['id']],mixed)]:
            assert not asset['error'] and asset['kind']=='audio' and asset['payloadReader']==c['owner'],(key,asset)
            assert digest(Path(asset['rawPath']))==c['sourceSha256']
            organized=base/'整理结果'/manifest['output']
            # Individual folders use a known voice filename; entries in the mixed ZIP carry a voice directory.
            wanted='语音' if base==mixed or not c['origin'] else '其他音频'
            assert manifest['category']==wanted and organized.suffix.lower()==expect.suffix,(key,organized,manifest)
            assert digest(organized)==c['outputSha256'] and digest(Path(asset['previewPath']))==c['outputSha256']
        ref=references[key]; ref_ok='error' not in ref and ref['decoded']==ref['expected']
        out=project/'整理结果'/org['output']; decoded=playback(ff,out)
        assert decoded==playback(ff,expect)
        if not ref_ok:
            assert tag in ('MP3','WAV') and c['origin'] and '\\air\\' in c['origin']['path'].lower() and 'channel mode Mono' in ref.get('error',''),(key,ref)
        scope=SCOPES.get(tag,('校验封装边界和所有 Vorbis 页并导出 Ogg。' if expect.suffix=='.ogg' else '按已验布局读取声道、采样率、位深和 PCM 载荷，导出标准 WAV。'))
        rows.append({**c,'implementation':'GameAudioPorts.cs','scope':scope,'reference':'GARbro 解码采样一致' if ref_ok else '原版拒绝此变体，按原流字节和 FFmpeg 实际解码核验','referenceDecode':ref.get('decoded'),**decoded,'category':org['category'],'packaged':True})
    dump(runroot/'本轮验收明细.json',rows)
    for kind,p in [(True,'实物验收.json'),(False,'构造验收.json')]:
        dump(runroot/p,[r for r in rows if bool(r['origin'])==kind])
    print(len({r['owner'] for r in rows}),'types;',len(rows),'folders;',sum(r['origin'] is not None for r in rows),'originals;',len(mixed_assets),'nested')
    return rows
if __name__=='__main__':
    p=argparse.ArgumentParser()
    for x in ('root','output','ffmpeg'):p.add_argument(x,type=Path)
    p.add_argument('--reuse',action='store_true')
    p.add_argument('command',nargs='+');a=p.parse_args()
    verify(a.root,a.output,a.command,a.ffmpeg,not a.reuse)
