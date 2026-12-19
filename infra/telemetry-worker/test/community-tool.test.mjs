import test from "node:test";
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { handleRequest, validateEvent } from "../src/index.js";

const url = "https://bluebox.example.invalid/v1/events";

function post(overrides = {}) {
  const p = { id: "demo-lines", revision: 1, name: "台詞リスト", category: "text", summary: "列出台词数量",
    runtime: "python3", usage: "python lines.py", lastVerifiedNote: "2 条", script: "print('你好')\r\n",
    dependencies: ["regex", "pillow"], ...overrides };
  const fingerprintHash = createHash("sha256").update(["community-tool", p.id, p.revision, p.name, p.category,
    p.summary, p.runtime, p.usage, p.lastVerifiedNote, p.script, ...p.dependencies].join("\0")).digest("hex");
  return { schemaVersion: 1, kind: "community-tool", appVersion: "1.2.0", osVersion: "Windows 10.0.22631",
    submissionMode: "manual", createdUtc: "2026-12-13T00:00:00Z", fingerprintHash,
    eventId: fingerprintHash.slice(0, 32), payload: p };
}

function fixture(failWrite = false) {
  const records = new Map();
  let calls = 0;
  const env = {
    GITHUB_TOKEN: "mock", GITHUB_REPO: "test/private",
    BLUEBOX_TELEMETRY_KV: {
      async get(key, type) {
        const v = records.get(key)?.value;
        return type === "json" && v ? JSON.parse(v) : v ?? null;
      },
      async put(key, value, options) {
        if (failWrite && key.startsWith("review:")) throw new Error("storage unavailable");
        records.set(key, { value, options });
      }
    }
  };
  const send = body => handleRequest(new Request(url, { method: "POST", headers: { "content-type": "application/json" },
    body: JSON.stringify(body) }), env, {}, async () => { calls++; throw new Error("unexpected upstream request"); });
  return { send, env, calls: () => calls, review: () => [...records].filter(([k]) => k.startsWith("review:")) };
}

test("A4 private review is independent of GitHub and never exposes source on GET", async () => {
  const f = fixture();
  delete f.env.GITHUB_TOKEN;
  const health = await (await handleRequest(new Request(new URL("/health", url)), f.env, {})).json();
  assert.equal(health.privateToolReview, true);
  assert.ok(health.supportedKinds.includes("community-tool"));
  const item = post();
  assert.equal(item.fingerprintHash, "b96587810895b24d7d09dd48cab22a31d5a8d24fd59d57b796e428b6eef52616");
  const response = await f.send(item);
  assert.equal(response.status, 202);
  assert.deepEqual(await response.json(), { ok: true, status: "accepted", eventId: item.eventId, review: "private" });
  const [[key, stored]] = f.review();
  assert.equal(key, "review:community-tool:v1:" + item.fingerprintHash);
  assert.equal(stored.options.expirationTtl, 30 * 86400);
  assert.deepEqual(JSON.parse(stored.value).payload, item.payload);
  assert.equal((await handleRequest(new Request(url + "/" + key), f.env, {})).status, 404);
  assert.equal(f.calls(), 0);
});

test("A4 concurrent repeats create one record, altered content cannot reuse fingerprint", async () => {
  const f = fixture();
  const item = post();
  const responses = await Promise.all([f.send(item), f.send(item), f.send(item)]);
  const statuses = await Promise.all(responses.map(async response => (await response.json()).status));
  assert.deepEqual(statuses.sort(), ["accepted", "deduplicated", "deduplicated"]);
  assert.equal(f.review().length, 1);
  const changed = structuredClone(item);
  changed.payload.script = "print('changed')";
  assert.equal((await f.send(changed)).status, 400);
  assert.equal((await f.send(post({revision: 2}))).status, 202);
  assert.equal(f.review().length, 2);
  assert.equal(f.calls(), 0);
});

test("A4 rejects other kinds, automatic mode, unknown fields, secrets, paths and oversized scripts", async () => {
  const f = fixture();
  for (const sample of [
    {...post(), submissionMode:"auto"}, {...post(), userNote:"hidden"},
    {...post(), kind:"unknown-engine"}, {...post(), kind:"extract-failure"}, {...post(), kind:"local-engine-recipe"},
    post({revision: 0}), post({privateConfig: "x"}), post({script:""}), post({script:"sample\u0000"}),
    post({script:"password='mysecret'"}), post({script:"data:image/png;base64,ABCD"}),
    post({script:"open('D:\\temp\\file')"}), post({script:"print('/home/u/private')"}),
    post({summary:"Token = 'x'"}), post({dependencies:["/tmp/example"]}), post({script:"a".repeat(1024)})
  ]) assert.equal(validateEvent(sample).ok, false);
  assert.equal((await f.send(post({script: "# hi\n".repeat(8192)}))).status, 413);
  assert.equal(f.review().length, 0);
  assert.equal(f.calls(), 0);
});

test("A4 write failure returns 503, no fallback publication", async () => {
  const f = fixture(true);
  assert.equal((await f.send(post())).status, 503);
  assert.equal(f.calls(), 0);
  assert.equal(f.review().length, 0);
});
