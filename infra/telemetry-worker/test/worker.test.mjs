import test from "node:test";
import assert from "node:assert/strict";
import { handleRequest, validateEvent, shouldPostMilestoneComment } from "../src/index.js";

function makeKv() {
  const map = new Map();
  return {
    map,
    async get(key, type) {
      if (!map.has(key)) return null;
      const val = map.get(key);
      return type === "json" ? JSON.parse(val) : val;
    },
    async put(key, val) {
      map.set(key, String(val));
    },
  };
}

function makeEvent(overrides = {}) {
  return {
    schemaVersion: 1,
    eventId: "0123456789abcdef0123456789abcdef",
    kind: "unknown-engine",
    appVersion: "1.1.0",
    osVersion: "Windows 10.0.22631",
    createdUtc: "2026-12-07T01:00:00Z",
    fingerprintHash: "a".repeat(64),
    payload: {
      extensionCounts: { ".exe": 1, ".dat": 1, ".dll": 1 },
      magicSamples: [{ anchor: "pe-overlay", offset: 0, headHex: "76666600", sizeBucket: "64MB-256MB" }],
      runtimeHints: ["live.dll"],
      readerTrials: [{ reader: "FrontWing.DatOpener", stage: "directory", reason: "directory-invalid" }],
    },
    ...overrides,
  };
}

function makePost(bodyObj, ip = "198.51.100.7") {
  return new Request("https://bluebox-telemetry.bluebox-rsh.workers.dev/v1/events", {
    method: "POST",
    headers: {
      "content-type": "application/json",
      "cf-connecting-ip": ip,
    },
    body: typeof bodyObj === "string" ? bodyObj : JSON.stringify(bodyObj),
  });
}

test("GET /health reports status without exposing secret", async () => {
  const res = await handleRequest(
    new Request("https://bluebox-telemetry.bluebox-rsh.workers.dev/health"),
    { GITHUB_REPO: "rsh-cyber/BlueBox-Telemetry", GITHUB_TOKEN: "github_pat_secret_placeholder_1234567890", BLUEBOX_TELEMETRY_KV: makeKv() },
    {}
  );
  assert.equal(res.status, 200);
  const body = await res.json();
  assert.equal(body.ok, true);
  assert.equal(body.githubConfigured, true);
  assert.equal(body.repo, "rsh-cyber/BlueBox-Telemetry");
  assert.equal(JSON.stringify(body).includes("github_pat"), false);
});

test("rejects payloads over 32 KiB", async () => {
  const big = JSON.stringify(makeEvent({ userNote: "x".repeat(400) })) + " ".repeat(33000);
  const res = await handleRequest(makePost(big), { BLUEBOX_TELEMETRY_KV: makeKv(), GITHUB_REPO: "rsh-cyber/BlueBox-Telemetry" }, {});
  assert.equal(res.status, 413);
});

test("redaction guard blocks Windows paths, UNC paths, tokens, and DPAPI seals", () => {
  const cases = [
    makeEvent({ userNote: "found in D:\\gal\\secret_game\\main.exe" }),
    makeEvent({ userNote: "located at \\\\nas01\\share\\game" }),
    makeEvent({ userNote: "token github_pat_abcdefghijklmnopqrstuvwxyz123456" }),
    makeEvent({ userNote: "seal dpapi-hmac-sha256:ff3f57d2097ebfe10a334d35c53bd029" }),
    makeEvent({
      kind: "local-engine-recipe",
      payload: {
        name: "Test Engine",
        executionKind: "ai-recipe",
        sourcePackagePath: "D:\\gal\\a.exe",
      },
    }),
  ];
  for (const sample of cases) {
    const v = validateEvent(sample);
    assert.equal(v.ok, false, `Expected rejection for ${JSON.stringify(sample)}`);
    assert.equal(v.code, "redaction_violation");
  }
});

test("returns 503 when GITHUB_TOKEN is missing", async () => {
  const env = { BLUEBOX_TELEMETRY_KV: makeKv(), GITHUB_REPO: "rsh-cyber/BlueBox-Telemetry" };
  const res = await handleRequest(makePost(makeEvent()), env, {});
  assert.equal(res.status, 503);
  const data = await res.json();
  assert.equal(data.code, "relay_not_configured");
});

test("creates issue once, deduplicates eventId, and aggregates same fingerprint without flooding", async () => {
  const kv = makeKv();
  const calls = [];
  const mockFetch = async (url, opts) => {
    calls.push({ url, body: JSON.parse(opts.body) });
    if (url.endsWith("/issues")) {
      return new Response(JSON.stringify({ number: 42 }), { status: 201 });
    }
    return new Response(JSON.stringify({ id: 99 }), { status: 201 });
  };
  const env = {
    BLUEBOX_TELEMETRY_KV: kv,
    GITHUB_REPO: "rsh-cyber/BlueBox-Telemetry",
    GITHUB_TOKEN: "test-token",
  };

  // 1st submission creates issue #42
  const r1 = await handleRequest(makePost(makeEvent({ eventId: "10000000000000000000000000000001" })), env, {}, mockFetch);
  assert.equal(r1.status, 202);
  assert.deepEqual(await r1.json(), { ok: true, status: "created", issueNumber: 42, count: 1 });
  assert.equal(calls.length, 1);
  assert.deepEqual(calls[0].body.labels, ["telemetry", "unknown-engine", "source:auto", "v1.1.0"]);

  // Exact same eventId is deduplicated
  const r1Dup = await handleRequest(makePost(makeEvent({ eventId: "10000000000000000000000000000001" })), env, {}, mockFetch);
  assert.equal(r1Dup.status, 202);
  assert.deepEqual(await r1Dup.json(), { ok: true, status: "deduplicated", issueNumber: 42, count: 1 });
  assert.equal(calls.length, 1);

  // 2nd, 3rd, 4th with same fingerprint aggregate silently (no new issues or comments)
  for (let i = 2; i <= 4; i++) {
    const r = await handleRequest(makePost(makeEvent({ eventId: `1000000000000000000000000000000${i}` })), env, {}, mockFetch);
    assert.equal(r.status, 202);
    assert.deepEqual(await r.json(), { ok: true, status: "aggregated", issueNumber: 42, count: i });
  }
  assert.equal(calls.length, 1);

  // 5th hits milestone -> posts aggregation comment
  const r5 = await handleRequest(makePost(makeEvent({ eventId: "10000000000000000000000000000005" })), env, {}, mockFetch);
  assert.equal(r5.status, 202);
  assert.deepEqual(await r5.json(), { ok: true, status: "aggregated", issueNumber: 42, count: 5 });
  assert.equal(calls.length, 2);
  assert.ok(calls[1].url.endsWith("/issues/42/comments"));
});

test("enforces hourly IP rate limit (429)", async () => {
  const kv = makeKv();
  const mockFetch = async () => new Response(JSON.stringify({ number: 7 }), { status: 201 });
  const env = {
    BLUEBOX_TELEMETRY_KV: kv,
    GITHUB_REPO: "rsh-cyber/BlueBox-Telemetry",
    GITHUB_TOKEN: "test-token",
  };
  for (let i = 1; i <= 20; i++) {
    const id = i.toString(16).padStart(32, "0");
    const r = await handleRequest(makePost(makeEvent({ eventId: id }), "203.0.113.9"), env, {}, mockFetch);
    assert.equal(r.status, 202);
  }
  const r21 = await handleRequest(makePost(makeEvent({ eventId: "f".repeat(32) }), "203.0.113.9"), env, {}, mockFetch);
  assert.equal(r21.status, 429);
  assert.ok(Number(r21.headers.get("retry-after")) > 0);
});

test("validates local-engine-recipe and extract-failure payloads", () => {
  assert.equal(
    validateEvent(
      makeEvent({
        kind: "local-engine-recipe",
        payload: {
          name: "LiveMaker VFF + Gale",
          engineId: "livemaker-vff",
          executionKind: "ai-recipe",
          extensions: [".exe"],
          magicAnchor: "pe-overlay",
          magicOffset: 0,
          magicHex: "76666600",
          summary: "VFF archive in PE overlay",
          algorithmNotes: "1) locate lv footer...",
        },
      })
    ).ok,
    true
  );
  assert.equal(
    validateEvent(
      makeEvent({
        kind: "extract-failure",
        payload: {
          engineId: "kirikiri",
          format: "XP3",
          errorCategory: "InvalidDataException",
          totalEntries: 500,
          rejectedEntries: 12,
        },
      })
    ).ok,
    true
  );
  assert.equal(shouldPostMilestoneComment(10, false), true);
  assert.equal(shouldPostMilestoneComment(11, false), false);
  assert.equal(shouldPostMilestoneComment(11, true), true);
});

test("includes gameTitle in Issue title, body, and new-title aggregation comments", async () => {
  const kv = makeKv();
  const calls = [];
  const mockFetch = async (url, opts) => {
    calls.push({ url, body: JSON.parse(opts.body) });
    return new Response(JSON.stringify({ number: 55 }), { status: 201 });
  };
  const env = {
    BLUEBOX_TELEMETRY_KV: kv,
    GITHUB_REPO: "rsh-cyber/BlueBox-Telemetry",
    GITHUB_TOKEN: "test-token",
  };
  const basePayload = makeEvent().payload;
  const r1 = await handleRequest(
    makePost(makeEvent({ eventId: "20000000000000000000000000000001", payload: { ...basePayload, gameTitle: "CorruptGarden2" } })),
    env,
    {},
    mockFetch
  );
  assert.equal(r1.status, 202);
  assert.ok(calls[0].body.title.includes("CorruptGarden2"));
  assert.ok(calls[0].body.body.includes("| Game Title | `CorruptGarden2` |"));

  const r2 = await handleRequest(
    makePost(makeEvent({ eventId: "20000000000000000000000000000002", payload: { ...basePayload, gameTitle: "CorruptGarden3" } })),
    env,
    {},
    mockFetch
  );
  assert.equal(r2.status, 202);
  assert.equal(calls.length, 2);
  assert.ok(calls[1].body.body.includes("CorruptGarden3"));
});

test("renders readable Markdown sections for local-engine-recipe issues", async () => {
  const kv = makeKv();
  const calls = [];
  const mockFetch = async (url, opts) => {
    calls.push({ url, body: JSON.parse(opts.body) });
    return new Response(JSON.stringify({ number: 77 }), { status: 201 });
  };
  const env = {
    BLUEBOX_TELEMETRY_KV: kv,
    GITHUB_REPO: "rsh-cyber/BlueBox-Telemetry",
    GITHUB_TOKEN: "test-token",
  };
  const r = await handleRequest(
    makePost(
      makeEvent({
        eventId: "30000000000000000000000000000001",
        kind: "local-engine-recipe",
        payload: {
          name: "LiveMaker VFF + Gale",
          engineId: "livemaker-vff",
          lineageId: "LE-20261206-BA53AF",
          revision: 1,
          executionKind: "ai-recipe",
          extensions: [".exe"],
          magicAnchor: "pe-overlay",
          magicOffset: 0,
          magicHex: "76666600",
          companionHints: ["live.dll", "live.lpb"],
          summary: "LiveMaker/GaleLive summary text.",
          algorithmNotes: "1) locate lv footer.\n2) decode Gale105/106.",
        },
      })
    ),
    env,
    {},
    mockFetch
  );
  assert.equal(r.status, 202);
  const body = calls[0].body.body;
  assert.ok(body.includes("| Engine ID | `livemaker-vff` |"));
  assert.ok(body.includes("| Lineage | `LE-20261206-BA53AF · v1` |"));
  assert.ok(body.includes("| Magic | `pe-overlay+0` · `76666600` |"));
  assert.ok(body.includes("### Recipe Summary\n\nLiveMaker/GaleLive summary text."));
  assert.ok(body.includes("### Algorithm Notes\n\n1) locate lv footer.\n2) decode Gale105/106."));
});

test("recreates issue automatically when commenting on a deleted issue returns 404 or 410", async () => {
  const kv = makeKv();
  const calls = [];
  let nextIssue = 100;
  const mockFetch = async (url, opts) => {
    calls.push({ url, body: JSON.parse(opts.body) });
    if (url.endsWith("/issues/100/comments")) {
      return new Response(JSON.stringify({ message: "Not Found" }), { status: 404 });
    }
    return new Response(JSON.stringify({ number: nextIssue++ }), { status: 201 });
  };
  const env = {
    BLUEBOX_TELEMETRY_KV: kv,
    GITHUB_REPO: "rsh-cyber/BlueBox-Telemetry",
    GITHUB_TOKEN: "test-token",
  };
  const r1 = await handleRequest(
    makePost(makeEvent({ eventId: "40000000000000000000000000000001" })),
    env,
    {},
    mockFetch
  );
  assert.deepEqual(await r1.json(), { ok: true, status: "created", issueNumber: 100, count: 1 });

  // Trigger a comment (via userNote) after issue #100 was deleted -> 404 -> auto-recreates issue #101
  const r2 = await handleRequest(
    makePost(makeEvent({ eventId: "40000000000000000000000000000002", userNote: "re-tested after cleanup" })),
    env,
    {},
    mockFetch
  );
  assert.equal(r2.status, 202);
  assert.deepEqual(await r2.json(), { ok: true, status: "created", issueNumber: 101, count: 1 });
  const fpKey = `fp:unknown-engine:${"a".repeat(64)}`;
  const stored = await kv.get(fpKey, "json");
  assert.equal(stored.issueNumber, 101);
  assert.equal(stored.count, 1);
});

test("distinguishes auto and manual submissionMode via labels, body, and aggregation comments", async () => {
  assert.equal(validateEvent(makeEvent({ submissionMode: "invalid" })).ok, false);
  assert.equal(validateEvent(makeEvent({ submissionMode: "auto" })).ok, true);
  assert.equal(validateEvent(makeEvent({ submissionMode: "manual" })).ok, true);

  const kv = makeKv();
  const calls = [];
  const mockFetch = async (url, opts) => {
    calls.push({ url, body: JSON.parse(opts.body) });
    return new Response(JSON.stringify({ number: 88 }), { status: 201 });
  };
  const env = {
    BLUEBOX_TELEMETRY_KV: kv,
    GITHUB_REPO: "rsh-cyber/BlueBox-Telemetry",
    GITHUB_TOKEN: "test-token",
  };

  // Auto report creates Issue #88 with source:auto
  const r1 = await handleRequest(
    makePost(makeEvent({ eventId: "50000000000000000000000000000001", submissionMode: "auto" })),
    env,
    {},
    mockFetch
  );
  assert.equal(r1.status, 202);
  assert.deepEqual(calls[0].body.labels, ["telemetry", "unknown-engine", "source:auto", "v1.1.0"]);
  assert.ok(calls[0].body.body.includes("| Source | `auto` (自动采集) |"));

  // Subsequent manual submission on same fingerprint posts a new-source comment
  const r2 = await handleRequest(
    makePost(makeEvent({ eventId: "50000000000000000000000000000002", submissionMode: "manual" })),
    env,
    {},
    mockFetch
  );
  assert.equal(r2.status, 202);
  assert.equal(calls.length, 2);
  assert.ok(calls[1].url.endsWith("/issues/88/comments"));
  assert.ok(calls[1].body.body.includes("Latest source: `manual` (用户提交; seen sources: `auto`, `manual`)"));
});

test("enforces global daily new-issue quota for auto submissions only without blocking manual or aggregations", async () => {
  const kv = makeKv();
  let nextIssue = 200;
  const mockFetch = async () => new Response(JSON.stringify({ number: nextIssue++ }), { status: 201 });
  const env = {
    BLUEBOX_TELEMETRY_KV: kv,
    GITHUB_REPO: "rsh-cyber/BlueBox-Telemetry",
    GITHUB_TOKEN: "test-token",
  };

  // Create 25 distinct auto issues across distinct IPs
  for (let i = 1; i <= 25; i++) {
    const id = `6${i.toString(16).padStart(31, "0")}`;
    const fp = `${i.toString(16).padStart(64, "0")}`;
    const ip = `198.51.101.${i}`;
    const r = await handleRequest(
      makePost(makeEvent({ eventId: id, fingerprintHash: fp, submissionMode: "auto" }), ip),
      env,
      {},
      mockFetch
    );
    assert.equal(r.status, 202);
  }

  // 26th distinct auto issue hits global auto quota (429 global_auto_quota_reached)
  const r26 = await handleRequest(
    makePost(makeEvent({ eventId: "6".repeat(32), fingerprintHash: "f".repeat(64), submissionMode: "auto" }), "198.51.101.99"),
    env,
    {},
    mockFetch
  );
  assert.equal(r26.status, 429);
  const d26 = await r26.json();
  assert.equal(d26.code, "global_auto_quota_reached");
  assert.ok(Number(r26.headers.get("retry-after")) > 0);

  // Aggregation onto an existing auto fingerprint STILL succeeds
  const rAgg = await handleRequest(
    makePost(makeEvent({ eventId: "7".repeat(32), fingerprintHash: `${(1).toString(16).padStart(64, "0")}`, submissionMode: "auto" }), "198.51.101.100"),
    env,
    {},
    mockFetch
  );
  assert.equal(rAgg.status, 202);
  assert.equal((await rAgg.json()).status, "aggregated");

  // Manual submission (new fingerprint) is NOT blocked by auto global quota
  const rManual = await handleRequest(
    makePost(
      makeEvent({
        eventId: "8".repeat(32),
        kind: "local-engine-recipe",
        fingerprintHash: "e".repeat(64),
        submissionMode: "manual",
        payload: { name: "Manual Recipe", executionKind: "ai-recipe" },
      }),
      "198.51.101.101"
    ),
    env,
    {},
    mockFetch
  );
  assert.equal(rManual.status, 202);
  assert.equal((await rManual.json()).status, "created");
});

function makeProposal() {
  const evidenceId = "e".repeat(64);
  return makeEvent({
    kind: "issue-proposal", submissionMode: "manual", appVersion: "1.1.3",
    payload: {
      schemaVersion: 1, proposalId: "9".repeat(32), revision: 1,
      evidence: {
        schemaVersion: 1, evidenceId, command: "extract", appVersion: "1.1.2",
        origin: "observed", facts: [{ id: "E1", name: "assets", value: "0" }], missing: [],
      },
      draft: {
        evidenceId, title: "Zero export", category: "bug", reproduction: "Run extract",
        actual: "零导出", expected: "Explain failure", impact: "Empty result", proposedChange: "Show a warning",
        acceptance: "Verify diagnostic", inference: "", missingEvidence: "", evidenceRefs: ["E1"],
      },
    },
  });
}

test("advertises the manual-only issue proposal contract and rejects malformed or private fields", async () => {
  const health = await handleRequest(new Request("https://test.example/health"), {}, {});
  assert.ok((await health.json()).supportedKinds.includes("issue-proposal"));
  assert.equal(validateEvent(makeProposal()).ok, true);
  const legitimate = makeProposal();
  legitimate.payload.draft.title = "TASK-078 evidence";
  legitimate.payload.evidence.facts.push({id: "E2", name: "source1.xp3.matchingSamples", value: "2"});
  legitimate.payload.evidence.facts.push({id: "E3", name: "candidate1.source2.coverage.temporary", value: "1"});
  legitimate.payload.evidence.facts.push({id: "E4", name: "entry1.duplicateOf", value: "3"});
  legitimate.payload.evidence.facts.push({id: "E5", name: "skippedDirectories", value: "1"});
  assert.equal(validateEvent(legitimate).ok, true);
  for (const mutate of [
    e => { e.submissionMode = "auto"; }, e => { delete e.submissionMode; },
    e => { e.payload.draft.evidenceRefs = ["E0"]; }, e => { e.payload.draft.acceptance = ""; },
    e => { e.payload.evidence.facts[0].name = "headerHex"; }, e => { e.payload.rawLog = "private"; },
    e => { e.payload.draft.title = "游戏D:\\private\\game"; }, e => { e.payload.draft.actual = "https://site.invalid/private"; },
    e => { e.payload.draft.reproduction = "token=secret"; }, e => { e.payload.status = "approved"; },
    e => { e.payload.draft.actual = "user@example.invalid"; },
    e => { e.payload.draft.title = "@someone"; }, e => { e.payload.draft.expected = "x".repeat(1201); },
    e => { e.payload.evidence.facts[0].name = "conversation"; },
    e => { e.payload.evidence.facts[0].name = "source1.rawBuffer"; },
    e => { e.payload.draft.actual = "/data/games/demo"; }, e => { e.osVersion = "user@example.com"; },
  ]) {
    const event = makeProposal();
    mutate(event);
    assert.equal(validateEvent(event).ok, false);
  }
});

test("parallel retries create one issue, and a new proposal always attaches the full reviewed supplement", async () => {
  const env = { BLUEBOX_TELEMETRY_KV: makeKv(), GITHUB_REPO: "test/private", GITHUB_TOKEN: "mock" };
  const writes = [];
  let fail = false;
  const github = async (url, options) => {
    if (fail) return new Response("", { status: 503 });
    writes.push({url, body: JSON.parse(options.body)});
    return Response.json({number: 32, id: 1}, {status: 201});
  };
  const send = event => handleRequest(makePost(event), env, {}, github);
  const event = makeProposal();
  const attempts = await Promise.all([send(event), send(event)]);
  const replies = await Promise.all(attempts.map(r => r.json()));
  assert.deepEqual(replies.map(r => r.status).sort(), ["created", "deduplicated"]);
  assert.ok(replies.every(r => r.issueNumber === 32));
  assert.equal(writes.length, 1);
  assert.match(writes[0].body.title, /bug.*Zero export/);
  assert.match(writes[0].body.body, /故障版本 1\.1\.2/);
  assert.match(writes[0].body.body, /E1  assets = 0/);
  assert.ok(writes[0].body.labels.includes("source:manual"));

  event.payload.draft.actual = "More evidence\n```\n## fake heading";
  assert.equal((await send(event)).status, 409, "an edited payload is never confirmed by an old receipt");
  assert.equal(writes.length, 1);
  event.eventId = "5".repeat(32);
  fail = true;
  assert.equal((await send(event)).status, 502);
  fail = false;
  assert.equal((await (await send(event)).json()).status, "aggregated");
  assert.equal(writes.length, 2);
  assert.match(writes[1].url, /issues\/32\/comments$/);
  assert.match(writes[1].body.body, /More evidence\n｀｀｀/);
  assert.match(writes[1].body.body, /Verify diagnostic/);
});

function proposalEnv() {
  return { GITHUB_REPO: "test/private", GITHUB_TOKEN: "mock", BLUEBOX_TELEMETRY_KV: makeKv() };
}

test("health separates GitHub configuration from storage readiness without making any write", async () => {
  for (const missing of ["GITHUB_TOKEN", "BLUEBOX_TELEMETRY_KV", null]) {
    const env = proposalEnv();
    if (missing) delete env[missing];
    const response = await handleRequest(new Request("https://test.example/health"), env, {}, () => assert.fail("health sent a request"));
    const body = await response.json();
    assert.equal(body.ok, !missing);
    assert.equal(body.githubConfigured, missing !== "GITHUB_TOKEN");
    assert.equal(body.kvConfigured, missing !== "BLUEBOX_TELEMETRY_KV");
    assert.equal(body.privateToolReview, missing !== "BLUEBOX_TELEMETRY_KV");
    assert.equal(body.recipeReceipts, !missing);
    assert.equal(body.submissionPreflightFacts, true);
    assert.equal(body.decodeIssues, true);
    assert.ok(body.supportedKinds.includes("issue-proposal"));
    assert.equal(env.BLUEBOX_TELEMETRY_KV?.map.size ?? 0, 0);
  }
});

test("same event ID cannot create two issues by racing different fingerprints", async () => {
  const env = proposalEnv();
  let created = 0;
  const github = async () => {
    const number = ++created;
    await new Promise(resolve => setTimeout(resolve, 10));
    return Response.json({ number }, { status: 201 });
  };
  const first = makeProposal();
  const second = { ...first, fingerprintHash: "b".repeat(64) };
  const results = await Promise.all([first, second].map(e => handleRequest(makePost(e), env, {}, github)));
  assert.deepEqual(results.map(r => r.status).sort(), [202, 409]);
  assert.equal(created, 1);
});

test("a malformed upstream issue or comment never creates a successful proposal receipt", async () => {
  for (const number of [-1, 0, true, "12", 0.5, 2 ** 54]) {
    const env = proposalEnv();
    const result = await handleRequest(makePost(makeProposal()), env, {}, async () => Response.json({ number }, { status: 201 }));
    assert.equal(result.status, 502);
    assert.equal([...env.BLUEBOX_TELEMETRY_KV.map.keys()].some(k => k.startsWith("proposal:")), false);
  }
  const env = proposalEnv();
  const post = async (event, response) => handleRequest(makePost(event), env, {}, async () => response);
  const event = makeProposal();
  assert.equal((await post(event, Response.json({ number: 23 }, { status: 201 }))).status, 202);
  event.eventId = "9".repeat(32);
  for (const bad of [new Response(""), Response.json({id: 0}), Response.json({number: 23})]) {
    assert.equal((await post(event, bad)).status, 502);
    assert.equal(env.BLUEBOX_TELEMETRY_KV.map.has("proposal:" + event.eventId), false);
  }
  assert.equal((await (await post(event, Response.json({id: 72}, {status: 201}))).json()).status, "aggregated");
});

test("rejects Unicode contacts, paths following Chinese punctuation and arbitrary OS metadata", () => {
  for (const value of ["测试@例子.中国", "本机路径：/data/private/user/file", "（/data/game/file）"]) {
    const e = makeProposal();
    e.payload.draft.actual = value;
    assert.equal(validateEvent(e).ok, false);
  }
  const e = makeProposal();
  e.osVersion = "custom-account-identifier";
  assert.equal(validateEvent(e).ok, false);
});

function mailEvent(command, facts) {
  const event = makeProposal();
  Object.assign(event.payload.evidence, { command, origin: "imported",
    facts: Object.entries(facts).map(([name, value], i) => ({ id: "E" + (i + 1), name, value: String(value) })) });
  return event;
}

async function renderMail(event) {
  let issue;
  const response = await handleRequest(makePost(event), proposalEnv(), {}, async (_, request) => {
    issue = JSON.parse(request.body);
    return Response.json({ number: 11 }, { status: 201 });
  });
  assert.equal(response.status, 202, await response.text());
  return issue;
}

test("mail separates affected version, package scope, extracted counts and sampled content", async () => {
  const event = mailEvent("extract", {
    "coverage.primaryGaps": 1, "coverage.unknown": 2, "coverage.auxiliary": 3,
    "packages.mainPackages": 11, "packages.directoryEntries": 21913, "packages.exportedContent": 9,
    "packages.unexportedEntries": 21903, "packages.rejectedEntries": 9,
    "source1.format": "EVB", "source1.directoryEntries": 6, "source1.exported": 0, "source1.unexported": 6,
    "source1.hasWarning": false, "source1.sampled": 3, "source1.verified": 2, "source1.verifiedContent": 1,
    "resources.voice": 0, "resources.pendingDecode": 4,
    "container1.extension": ".xp3", "container1.packageCount": 9, "container1.unreadablePackages": 0,
    "protected1.extension": ".tlg", "protected1.unverified": 32,
  });
  event.payload.evidence.missing = ["additionalFacts"];
  const {title,body} = await renderMail(event);
  assert.match(title, /extract.*1\.1\.2.*Zero export/);
  for (const term of ["发送端", "导入报告", "主体缺口 1", "用途待核 2", "辅助来源 3", "非临时来源 11",
    "目录项 21913", "内容导出 9", "未导出 21903", "拒绝 9", "角色语音 0", "待解码 4", "EVB",
    "包内警告 无", "抽验 3", "通过 2", "主体通过 1", ".tlg", "未验证 32", "已截断", "修复验收"])
    assert.ok(body.includes(term), term);
  assert.ok(body.indexOf("主体缺口") < body.indexOf("提案编号"));
  for (const f of event.payload.evidence.facts) assert.ok(body.includes(f.id + "  " + f.name + " = " + f.value));
  assert.doesNotMatch(body, /21904|可用资源 9|全部通过/);
});

test("old, empty and non-extraction reports never invent resources, registration or incident OS", async () => {
  const old = mailEvent("extract", {exitCode: 0, ok:true, assets: null, lines:null});
  delete old.payload.evidence.appVersion;
  old.payload.evidence.missing = ["appVersion","assets","reasonCode"];
  const {body} = await renderMail(old);
  assert.match(body, /故障版本 未知/);
  assert.match(body, /资源记录 空值/);
  assert.doesNotMatch(body, /资源记录 0|已登记|故障系统|主体缺口 0/);
  const cli = await renderMail(mailEvent("voice-align", {"error.type":"ArgumentException", exitCode:1}));
  assert.match(cli.body, /退出码 1/);
  assert.match(cli.body, /异常类型 ArgumentException/);
  assert.doesNotMatch(cli.body, /主体缺口|资源抽验|封包诊断/);
  const scan = await renderMail(mailEvent("scan", {"entry1.duplicateOf":0, "candidate1.source1.attempted":false,
    "candidate1.source1.exported":0, "candidate1.source1.directoryEntries":6}));
  assert.match(scan.body, /重复入口指向 0/);
  assert.match(scan.body, /未尝试导出/);
  assert.doesNotMatch(scan.body, /导出失败|零导出失败|导出 0|未导出 6/);
  const untried = await renderMail(mailEvent("scan", { "source1.directoryEntries": 8, "source1.exported": 0,
    "source1.unexported": 8, "coverage.primaryGaps": 1, "source1.sourceRole": "primary" }));
  assert.doesNotMatch(untried.body, /主体缺口 1|导出 0|未导出 8/);
  assert.match(untried.body, /扫描未确认导出状态/);
  assert.match(untried.body, /source1.unexported = 8/);
});

test("decode reports require typed metadata and render only projected diagnostics", async () => {
  const health = await handleRequest(new Request("https://test.example/health"), proposalEnv(), {});
  assert.equal((await health.json()).decodeIssues, true);
  const {body} = await renderMail(mailEvent("decode", {exitCode:3, reasonCode:"decoder-rejected",
    "decode.format":"png", "decode.inputBytes":130, "decode.framed":true}));
  assert.match(body, /decode\.format = png/);
  for (const [name,value] of [["decode.path","hidden"],["decode.format","private"],["decode.inputBytes","-1"],["decode.framed","maybe"]])
    assert.equal(validateEvent(mailEvent("decode", {[name]:value})).ok,false,name);
});

test("extended evidence requires explicit capability and compact, typed facts", async () => {
  const health = await handleRequest(new Request("https://test.example/health"), proposalEnv(), {});
  assert.equal((await health.json()).issueEvidenceVersion, 2);
  for (const [name,value] of [["source1.hasWarning","user"],["resources.voice","-2"],["resources.private","1"],
    ["container1.extension",".secret"],["protected1.extension",".exe"],["container4.packageCount","1"],
    ["protected1.unverified","1.5"],["source1.verifiedContent","1e23"],["source1.looksLikeText","1"]])
    assert.equal(validateEvent(mailEvent("diagnose", {[name]:value})).ok,false,name);
});

test("TASK-114 imported preflight codes are allowed independently and together only for local-engine propose", async () => {
  const command = "local-engine propose";
  const facts = { "submissionPreflight.stage": "payload", "submissionPreflight.rule": "signature-content",
    "submissionPreflight.field": "magicHex" };
  for (const [name, good] of Object.entries(facts)) {
    assert.equal(validateEvent(mailEvent(command, { [name]: good })).ok, true);
    assert.equal(validateEvent(mailEvent("extract", { [name]: good })).ok, false);
    const forged = mailEvent(command, { [name]: good });
    forged.payload.evidence.origin = "observed";
    assert.equal(validateEvent(forged).ok, false);
    for (const invalid of ["script", "folder/fixture.dat", "x".repeat(65), "private"])
      assert.equal(validateEvent(mailEvent(command, { [name]: invalid })).ok, false);
  }
  assert.equal(validateEvent(mailEvent(command, { "submissionPreflight.message": "script" })).ok, false);
  const { body } = await renderMail(mailEvent(command, facts));
  for (const [name, value] of Object.entries(facts)) assert.ok(body.includes(name + " = " + value));
});

test("TASK-114 filters filenames, relative paths and pairing shapes without rejecting public digests or runtime facts", () => {
  const code = "f".repeat(32);
  for (const name of ["package1.format", "package1.reader", "source1.engineId", "readerId", "engine", "candidate1.source1.reader"])
    for (const value of ["fixture.xp3", code, "invented-private-label"])
      assert.equal(validateEvent(mailEvent("extract", { [name]: value })).ok, false, name);
  for (const actual of [code, "编号 " + code, "folder/fixture.dat", "folder\\fixture.dat", "路径 子目录/内容.xp3"])
  {
    const event = makeProposal();
    event.payload.draft.actual = actual;
    assert.equal(validateEvent(event).ok, false);
  }
  const digest = "a".repeat(64);
  const valid = mailEvent("extract", { "source1.format": "XP3", "source1.reader": "kirikiri",
    "entry2.index": digest, "entry2.role": "content-sha256", "entry3.format": "1.2.0-a",
    "entry3.reader": "ingest", "entry3.role": "extractor" });
  valid.payload.draft.actual = "0/12 · SHA-256 " + digest;
  assert.equal(validateEvent(valid).ok, true);
});

function recipeFixture() {
  const env = proposalEnv();
  const kv = env.BLUEBOX_TELEMETRY_KV;
  const first = makeEvent({ kind: "local-engine-recipe", payload: { name: "Archive", executionKind: "ai-recipe" } });
  const second = { ...first, eventId: "4".repeat(32), submissionMode: "manual", userNote: "Reviewed supplement." };
  const issues = [], comments = [];
  const state = { failNext: "", writes: 0 };
  const relay = async (url, options) => {
    const rows = url.includes("/comments") ? comments : issues;
    if (options.method === "GET") {
      if (state.failNext === "bad-list") {
        state.failNext = "";
        return Response.json({ error: "unexpected" });
      }
      return Response.json(rows);
    }
    const failure = state.failNext;
    state.failNext = "";
    state.writes++;
    if (failure === "timeout") throw new Error("timeout");
    if (failure === "bad-ack") return Response.json({ id: -1 });
    if (failure) return Response.json({}, { status: failure });
    const record = { id: rows.length + 100, number: 42, body: JSON.parse(options.body).body };
    rows.push(record);
    return Response.json(record, { status: 201 });
  };
  const post = event => handleRequest(makePost(event), env, {}, relay);
  return { first, second, issues, comments, state, kv, post };
}

test("TASK-114 failed recipe supplements remain pending and retries confirm a single comment", async () => {
  for (const failure of [502, 429, "timeout", "bad-ack"]) {
    const { first, second, comments, issues, state, kv, post } = recipeFixture();
    const base = await (await post(first)).json();
    assert.deepEqual(base, { ok: true, status: "created", eventId: first.eventId, issueNumber: 42, count: 1 });
    state.failNext = failure;
    const rejected = await post(second);
    assert.equal(rejected.status, failure === 429 ? 429 : failure === "timeout" ? 503 : 502);
    assert.equal((await rejected.json()).ok, false);
    const key = "recipe:" + second.eventId;
    assert.equal(kv.map.has(key), false);
    assert.ok(kv.map.has(key + ":pending"));
    assert.equal(kv.map.get(key + ":pending").includes(second.userNote), false);
    assert.equal((await kv.get("fp:local-engine-recipe:" + first.fingerprintHash, "json")).count, 1);
    assert.equal((await post({ ...second, userNote: "Changed bytes" })).status, 409);
    const attempts = await Promise.all([post(second), post(second)]);
    const receipts = await Promise.all(attempts.map(r => r.json()));
    assert.deepEqual(receipts.map(r => r.status).sort(), ["aggregated", "deduplicated"]);
    assert.ok(receipts.every(r => r.ok && r.issueNumber === 42 && r.count === 2 && r.eventId === second.eventId));
    assert.equal(issues.length, 1);
    assert.equal(comments.length, 1);
    assert.ok(comments[0].body.includes(second.userNote));
    assert.equal((await post({ ...second, fingerprintHash: "b".repeat(64) })).status, 409);
  }
});

test("TASK-114 interrupted upstream writes recover by marker, posted journal or fingerprint receipt", async () => {
  for (const stage of ["pending", "posted", "fp", "final", "creation"]) {
    const { first, second, comments, issues, state, kv, post } = recipeFixture();
    if (stage !== "creation") await post(first);
    const event = stage === "creation" ? first : second;
    const key = "recipe:" + event.eventId;
    const blocked = stage === "fp" ? "fp:local-engine-recipe:" + event.fingerprintHash :
      stage === "final" ? key : key + (stage === "pending" ? ":pending" : ":posted");
    const put = kv.put.bind(kv);
    kv.put = async (name, value) => {
      if (name === blocked) throw new Error("interrupted");
      await put(name, value);
    };
    assert.equal((await post(event)).status, 503);
    assert.equal(kv.map.has(key), false);
    kv.put = put;
    if (stage === "posted" || stage === "creation") {
      state.failNext = "bad-list";
      assert.equal((await post(event)).status, 503);
    }
    const reply = await (await post(event)).json();
    assert.ok(reply.ok && reply.eventId === event.eventId);
    assert.equal(reply.count, stage === "creation" ? 1 : 2);
    assert.equal(issues.length, 1);
    assert.equal(comments.length, stage === "creation" ? 0 : 1);
    assert.equal(state.writes, issues.length + comments.length);
    assert.equal((await (await post(event)).json()).status, "deduplicated");
  }
});

test("TASK-114 a legacy unbound receipt is not proof of an upstream supplement", async () => {
  const { first, kv, state, post } = recipeFixture();
  kv.map.set("evt:" + first.eventId, JSON.stringify({ issueNumber: 42, count: 2 }));
  assert.equal((await post(first)).status, 409);
  assert.equal(state.writes, 0);
});

test("ordinary bug summaries keep the declared scope and fence untrusted text", async () => {
  const event = mailEvent("workspace", {"project1.existsOnDisk":false, "project1.availability":"missing"});
  Object.assign(event.payload.draft, {actual:"line\n```\n## Injected", inference:"guess", missingEvidence:"unknown"});
  const {body} = await renderMail(event);
  assert.match(body, /磁盘存在 否/);
  assert.match(body, /推断（未证实）/);
  assert.match(body, /待补证据/);
  assert.doesNotMatch(body, /\n```\n## Injected/);
});

test("TASK-130 relay accepts v2 coarse submissionPreflight.field values and rejects granular paths", () => {
  const allowed = [
    "declarativeSpec.specVersion",
    "declarativeSpec.directoryTransforms",
    "declarativeSpec.directoryResetPerEntry",
    "declarativeSpec.payloadTransforms",
    "declarativeSpec.compressionParameters",
  ];
  for (const field of allowed) {
    const event = mailEvent("local-engine propose", {
      "submissionPreflight.stage": "payload",
      "submissionPreflight.rule": "private-value",
      "submissionPreflight.field": field,
    });
    const res = validateEvent(event);
    assert.deepEqual(res, { ok: true }, `Expected coarse v2 field ${field} to pass relay validation`);
  }
  const granular = mailEvent("local-engine propose", {
    "submissionPreflight.stage": "payload",
    "submissionPreflight.rule": "private-value",
    "submissionPreflight.field": "declarativeSpec.payloadTransforms[0].tableHex",
  });
  assert.equal(validateEvent(granular).ok, false, "Granular indexed v2 field must be rejected by relay");
});
