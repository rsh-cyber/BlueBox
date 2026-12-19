"""Run against an isolated CLI copy. Verifies both tool transports with identical local evidence."""
import json
import pathlib
import subprocess
import sys
import uuid

cli = pathlib.Path(sys.argv[1]).resolve(strict=True)
root = pathlib.Path(sys.argv[2]) / ('intake-' + uuid.uuid4().hex)
stage = root / "input"
stage.mkdir(parents=True)
source = root / "source"
source.mkdir()
script = stage / "scene.txt"
script.write_text("Hello\n"*32, encoding="utf-8")
manifest = stage / "ingest-manifest.json"
rows = [dict(kind="message", original="Hello", sourceScript=script.name, sourceLine=i) for i in range(1, 33)]
def write_input():
    manifest.write_text(json.dumps(dict(schemaVersion=1,sourceRoot=str(source), dialogue=rows)), encoding="utf-8")

def check(ok, test):
    if not ok:
        raise RuntimeError("FAIL " + test)
    print("PASS " + test)

def run(*args):
    r = subprocess.run([str(cli), *args, "--quiet"], capture_output=True, timeout=60)
    e = json.loads(r.stdout)
    assert r.returncode == e["exitCode"] and e["ok"], e.get("error")
    return e

assert not (cli.parent / 'BlueBox.blind-test').exists()
write_input()
with subprocess.Popen([str(cli), "--mcp", "--quiet"], stdin=subprocess.PIPE,
        stdout=subprocess.PIPE, text=True, encoding='utf-8', cwd=root) as proc:
    serial = 0
    def rpc(method, params):
        global serial
        serial += 1
        message = dict(jsonrpc="2.0",method=method,params=params)
        notify = method.startswith("notifications/")
        if not notify:
            message["id"] = serial
        proc.stdin.write(json.dumps(message) + "\n")
        proc.stdin.flush()
        if not notify:
            response = json.loads(proc.stdout.readline())
            assert "result" in response and response.get("id")==serial, response.get("error")
            return response["result"]

    def call(name, **kwargs):
        reply = rpc("tools/call", dict(name="bluebox_"+name,arguments=kwargs))
        data = reply["structuredContent"]
        assert data == json.loads(reply["content"][0]["text"])
        assert data['ok'] and not reply['isError'], data.get("error")
        return data

    try:
        rpc("initialize", dict(protocolVersion="2025-11-25",capabilities={},clientInfo={"name":"intake-tests","version":"1"}))
        rpc("notifications/initialized", {})
        tools = {item["name"]:item for item in rpc("tools/list", {})["tools"]}
        for method, flags in (("ingest",["strict","reviewId","summary"]),("patch",["preflight","summary"]),("diagnose",["quick","timings"])):
            service = tools["bluebox_"+method]
            check(set(flags).issubset(service["inputSchema"]["properties"]),method+" options")
            check("issueSummary" in service["outputSchema"]["properties"],method+" shared status")
        plain = root/"no-source"
        plain.mkdir()
        # No declared source root is advisory for an otherwise valid local project.
        (plain/"scene.txt").write_text("A real line of plain text.\n",encoding="utf-8")
        old = call("ingest",stagedDir=str(plain),output=str(root/"legacy"))
        check(old["exitCode"]==0 and old["warningCount"]>0, "advisory warnings retain exit 0")
        caps = run("capabilities","--summary")["data"]
        check(caps["intake"]["strict"] and caps["intake"]["patchPreflight"] and caps["diagnostics"]["quick"], "runtime feature discovery")
        fail = call("probe",path=str(stage),mode="manifest")
        fail2 = run("probe",str(stage),"--mode","manifest")
        check(fail["exitCode"] == 2 and fail["partial"] and fail['data']['dialogueReview']==fail2['data']['dialogueReview'],"probe parity")
        denied = root/"blocked"
        report = call("ingest",stagedDir=str(stage),output=str(denied),strict=True,summary=True)
        check(not denied.exists() and not report["data"]["published"] and report['issueSummary'][0]['count']==32,"strict direct call")
        partial = call("ingest",stagedDir=str(stage),output=str(root/"partial"),summary=True)
        check(partial['warningCount']>=32 and len(partial['warnings'])<=12 and partial['omittedWarnings']>0 and partial['issueSummary'][0]['count']==32,"summary preserves total")
        for row in rows:
            row["kind"]="narration"
        write_input()
        ok = run("probe",str(stage),"--mode","manifest")
        rid = ok['data']['dialogueReview']['reviewId']
        project = root/"good"
        result = call("ingest",stagedDir=str(stage),output=str(project),reviewId=rid,summary=True)
        check(result['data']['imported']==32 and result['data']['published'] and result['data']['rejected']==0,"bound strict publish")
        patch = root/"patch"
        patch.mkdir()
        wrong = dict(rows[0],voiceAssetId="existing")
        (patch / "patch-manifest.json").write_text(json.dumps(dict(schemaVersion=1,addDialogue=[wrong])),encoding="utf-8")
        pv = call("patch",project=str(project),patch=str(patch),preflight=True)
        check(not pv['data']['canProceed'] and "voiceRelativePath" in str(pv['issueSummary']),"patch hint")
        q = call("diagnose",project=str(project),quick=True,timings=True)
        check(q['partial'] and q['data']['verification']['state']=="not-rechecked" and 'timings' in q['data'],"historical status")
    finally:
        proc.stdin.close()
        proc.wait(timeout=20)
