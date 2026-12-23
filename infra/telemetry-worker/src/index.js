const MAX_BODY_BYTES = 32 * 1024;
const MAX_JSON_DEPTH = 8;
const MAX_JSON_NODES = 500;
const MAX_USER_NOTE_LENGTH = 500;
const HOURLY_IP_LIMIT = 20;
const DAILY_IP_LIMIT = 60;
const GLOBAL_DAILY_AUTO_NEW_ISSUES_LIMIT = 25;
const EVENT_DEDUPE_TTL_SECONDS = 7 * 24 * 60 * 60;

const ALLOWED_KINDS = new Set([
  "unknown-engine",
  "extract-failure",
  "local-engine-recipe",
  "issue-proposal",
  "community-tool",
]);

const ALLOWED_TOP_LEVEL_KEYS = new Set([
  "schemaVersion",
  "eventId",
  "kind",
  "appVersion",
  "osVersion",
  "createdUtc",
  "fingerprintHash",
  "payload",
  "userNote",
  "submissionMode",
]);

const ALLOWED_SUBMISSION_MODES = new Set(["auto", "manual"]);

const SENSITIVE_PATTERNS = [
  { name: "windows_drive_path", re: /(?:^|[\s"'(\[=;,])[A-Za-z]:[\\/]/ },
  { name: "unc_path", re: /\\\\[A-Za-z0-9._-]+\\[A-Za-z0-9$._-]+/ },
  { name: "unix_home_path", re: /(?:^|[\s"'(\[=;,])\/(?:Users|home)\/[^/\s"'\\]+/i },
  { name: "github_token", re: /\b(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{20,}\b|\bgithub_pat_[A-Za-z0-9_]{20,}\b/ },
  { name: "api_key_token", re: /\bsk-[A-Za-z0-9_-]{20,}\b|\bBearer\s+[A-Za-z0-9._-]{20,}/i },
  { name: "dpapi_seal", re: /dpapi-hmac-sha256:[0-9a-f]{16,}/i },
];

const EVENT_ID_RE = /^(?:[0-9a-f]{32}|[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$/i;
const SHA256_RE = /^[0-9a-f]{64}$/i;
const SEMVER_RE = /^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-[0-9A-Za-z.-]+)?$/;
const ISO_UTC_RE = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?Z$/;
const REPO_RE = /^[A-Za-z0-9_.-]+\/[A-Za-z0-9_.-]+$/;

function jsonResponse(body, status = 200, extraHeaders = {}) {
  return new Response(JSON.stringify(body), {
    status,
    headers: {
      "content-type": "application/json; charset=utf-8",
      "cache-control": "no-store",
      "x-content-type-options": "nosniff",
      ...extraHeaders,
    },
  });
}

async function readBoundedText(request, maxBytes) {
  const contentLength = request.headers.get("content-length");
  if (contentLength !== null) {
    const parsed = Number(contentLength);
    if (!Number.isFinite(parsed) || parsed < 0 || parsed > maxBytes) {
      return { ok: false, status: 413, code: "payload_too_large", message: "Request body exceeds 32 KiB limit." };
    }
  }
  if (!request.body) {
    return { ok: false, status: 400, code: "empty_body", message: "Request body is required." };
  }
  const reader = request.body.getReader();
  const chunks = [];
  let total = 0;
  try {
    while (true) {
      const { done, value } = await reader.read();
      if (done) break;
      total += value.byteLength;
      if (total > maxBytes) {
        await reader.cancel();
        return { ok: false, status: 413, code: "payload_too_large", message: "Request body exceeds 32 KiB limit." };
      }
      chunks.push(value);
    }
  } finally {
    reader.releaseLock();
  }
  const merged = new Uint8Array(total);
  let offset = 0;
  for (const chunk of chunks) {
    merged.set(chunk, offset);
    offset += chunk.byteLength;
  }
  const decoder = new TextDecoder("utf-8", { fatal: true });
  try {
    return { ok: true, text: decoder.decode(merged), bytes: total };
  } catch {
    return { ok: false, status: 400, code: "invalid_utf8", message: "Request body must be valid UTF-8." };
  }
}

function inspectJsonSafety(value, path = "$", depth = 0, state = { nodes: 0 }) {
  if (depth > MAX_JSON_DEPTH) {
    return { code: "json_too_deep", message: `JSON nesting exceeds maximum depth (${MAX_JSON_DEPTH}).` };
  }
  state.nodes++;
  if (state.nodes > MAX_JSON_NODES) {
    return { code: "json_too_complex", message: `JSON exceeds maximum node count (${MAX_JSON_NODES}).` };
  }
  if (typeof value === "string") {
    for (const rule of SENSITIVE_PATTERNS) {
      if (rule.re.test(value)) {
        return {
          code: "redaction_violation",
          message: `Blocked potentially unredacted value (${rule.name}) at ${path}.`,
        };
      }
    }
    return null;
  }
  if (Array.isArray(value)) {
    for (let i = 0; i < value.length; i++) {
      const err = inspectJsonSafety(value[i], `${path}[${i}]`, depth + 1, state);
      if (err) return err;
    }
    return null;
  }
  if (value !== null && typeof value === "object") {
    for (const [key, child] of Object.entries(value)) {
      if (key === "__proto__" || key === "constructor" || key === "prototype") {
        return { code: "invalid_key", message: `Disallowed key ${key}.` };
      }
      const err = inspectJsonSafety(child, `${path}.${key}`, depth + 1, state);
      if (err) return err;
    }
  }
  return null;
}

const issueFields = ["evidenceId", "title", "category", "reproduction", "actual", "expected", "impact",
  "proposedChange", "acceptance", "inference", "missingEvidence", "evidenceRefs"];
const issueCommands = new Set(["scan", "extract", "diagnose", "workspace", "project register", "voice-align", "local-engine propose", "decode"]);
const privateIssueText = /[a-z]:[\\/]|\\\\|(?:https?|file|ftp):|www\.|(?:^|[\s(])(?:\.{0,2}|~)[\\/]\S|[\\/](?:etc|var|mnt|opt|tmp|Users|home)[\\/]|(?:github_pat_|gh[pousr]_|\bsk-|bearer\s)|(?:password|token|secret|api[_-]?key|authorization)\s*[:=]|(?:\d{1,3}\.){3}\d{1,3}\b|@\w+|!\[|]\s*\(|<[^>]*>|[\x00-\x08\x0b\x0c\x0e-\x1f]/i;
const draftLimit = { title: 120, reproduction: 2000, actual: 1200, expected: 1200, impact: 800,
  proposedChange: 1200, acceptance: 1600, inference: 800, missingEvidence: 800 };
// Mirror IssueProposalEvidence.Project. Unknown fields must never become free-form upload channels.
const factNames = new Set([
  "exitCode", "ok", "error.type", "error.code", "outcome", "reasonCode", "diagnosticOnly", "stage", "engineId",
  "engine", "readerId", "assets", "lines", "filesVisited", "accessFailures", "skippedDirectories", "truncated", "probeLimited", "depthLimited", "projectCount",
  "registered", "alreadyRegistered", "preflightCode", "mode", "registration.registered", "registration.alreadyRegistered",
  "packages.totalPackages", "packages.mainPackages", "packages.unreadablePackages", "packages.unexportedEntries",
  "packages.rejectedEntries", "packages.partialDirectories", "packages.exportedContent", "packages.directoryEntries",
  "warningCount",
]);
const coverageFacts = new Set(["coverage.state", "coverage.primary", "coverage.auxiliary", "coverage.unknown",
  "coverage.temporary", "coverage.primaryGaps", "coverage.recognizedArchives", "coverage.unreadablePrimary", "coverage.zeroExports"]);
const rowFacts = new Set([
  "extension", "format", "engineId", "reader", "role", "sourceRole", "diagnosticCode", "reasonCode", "directoryReadable",
  "directoryEntries", "exported", "exportedContent", "unexported", "rejectedEntries", "attempted", "existingNotVerified",
  "fileSize", "isPe", "existsOnDisk", "availability", "canStart", "xp3.status", "xp3.protectedEntries",
  "xp3.matchingSamples", "xp3.voteSamples",
  "index", "duplicateOf",
]);
// These extensions are fixed tokens shared with IssueProposalEvidence, never report keys or filenames.
const containerExtension = /^\.(?:xp3|fpk|pak|arc|dat|exe|bin|pck|rpa|wolf|rgssad|rgss2a|rgss3a|asar|vfs|pac|pack|pfs|gpk|afa|ald|war|ypf|zip|7z|rar|iso|cab|cpk|unity3d|bundle|assets|lib|nsa|sar|int|bsa|grp|paz|mbl|szs|hed|dxa|pfa|npa)$/;
const resourceExtension = /^\.(?:png|jpg|jpeg|webp|bmp|gif|tlg|psb|pbd|dds|tga|ogg|wav|opus|mp3|flac|m4a|wma|mid|mp4|mpg|mpeg|wmv|avi|webm|ogv|mkv|m4v|ks|tjs|txt|csv|json|xml|scn|s|scr|mes|rpy|rpyc|lua|bin|dat)$/;
const resourceLabels = {
  images: "图像", voice: "角色语音", otherAudio: "其他音频", video: "视频", scripts: "脚本",
  pendingDecode: "待解码", pendingClassification: "待分类（含待解码）",
};
const sourceKey = /^((?:source|package|entry|project|candidate[1-9]\d*\.source)[1-9]\d*)\.(.+)$/;

// Compared against BlueBox.Core by the offline contract test. Only identifier-shaped
// built-ins are public. User-defined reader names and source filenames stay local.
const feedbackIds = new Set([
  "7z a5r a98 aap aar abc abm abmp7 acd acg acv adp adp4 adpack32 ads advdx advdx-pkd adx afa afs agf aiff air ajp",
  "akb alb ald alf alk alo am2 amap ami ampv an1 ani ant aog aoimy aos aosv2 ap ap-0 ap-2 ap-3 aps aps3 aqa ar2",
  "arc arc0 arc3 arc4 arcc arcg arch arcx ard arf argb ark artemis artemis-ast ary asar ast atx avc avg32 avi awf",
  "axr b5 bbm bc bcd bcf bdf bdt bet bgd bgi bgi-arc20 bgi-bw bgi-packfile bgi-scenario bgi1 bgi20 bgra bin-cue",
  "bip biz bjr bm2 bm_ bmd bmp bmx bmz bnd box bpa bpc bpd bpe bpic brg bruns bruns-bso bruns-eenc bruns-um3 bsa",
  "bsc bsg c24 c25 c2d cab caf catalog-archives catscene catsystem2 cb cbf cbm ccd-img ccf ccn cdi cdt cf cfp cg",
  "cgd cgf chd chr cii clm cls cmb cmp compressedbg compressedbg_mt cp2 cp3 cpa cpb cpc cpk cpz cpz1 cpz2 crm crx",
  "crxd crz csaf csf ct ctf cwd cwl cwp cwv cx cz daf1 daf2 dar dbm dcf ddp2 ddp3 dds des98 det dgc dl1 dlb dm dns",
  "dpc dpf dpk dpm dpng dpo dref drg drs dwq dwv dxa dxr dzi dzp ed8 edim edt egn elg eme entis entis-script eog",
  "ep1 epa epeg epf epk eri erp esd evb exe ext ezs fa2 fb fcb fcd fg fga fgp fjsys flac flat flk flt fpd fpk frm",
  "fsb5 fvp fvp-bin g g00 g2 g24 g2408a g24a gal gam gamedat gamemaker-qoi gamemaker-win gan gax gbc gbp gcc gcmp",
  "gcp gdf gdt gec gef gem gfb gg2 gga ggd ggf ggp ggs gh gif gim giz godot-ctex godot-ogg godot-pck godot-stex",
  "gp1 gp8 gpc gpc7 gpd gph gpk gpk2 gps gpx gr gr2 gr3 gra grb grc grd grp grx gsa gsc gsd gsdata gsp gspack",
  "gspic gss gto gtx gwd gx gxp gxt gyu hbm hca hcb hfa hg-2 hg-3 hg2 hhp him4 him5 hip hiz hmp hot htf i24 iaf",
  "iar icns ida ies ifl ifp ifx iga igf ikm iks ima img img2 imp ipf iph ipq ipt isa isd isg iso9660 it j2k jbp",
  "jmg jp2 jpeg jpx k2 k3 k4 k5 kag kar kbm kcap kg kgd kgd1 kgf kgp kgr kif kinetic kinetic-pak kirikiri koe kog",
  "kpc ksl ktx kwf lac lag lax lb5 lfg lgf lib libp libu lim live2d-cubism2 live2d-cubism3 livemaker livemaker-lsb",
  "lmg lpg lpk lsg lst lwg lz4 lzs mag mai majiro mal mbf mbl mbm mbp mca mcg md mdf-mds med mfc mfg mfs mg1 mg2",
  "mgd mgf mgo mgpk mgpk0 mgr mgs mgx mi2 mi3 mi4 mia midi mif mio mip mja mkv ml2 mma mng mnv mod moe mp3 mpeg-ps",
  "mpk mrg mrl msdelta msf msk0 msu mtg mtl muw mv mv2 mwp mzp naf nbmp ncg ncl nfs ng3 ngc ngp ngw nitroplus",
  "nitroplus-nss nmt nnn-spt noa nor npa npa-sg npf npk npp nrg ns2 nsa nsc nscripter nsf nwa nwk odn ogg oggpak",
  "ogv opf opk opus ovk owp p00 p16 p2t pac pac1 packdat pacl pactex pad pak pan paz pb pb00 pb2 pb3 pbm pbx pbz",
  "pcarc pcf pcg pck pcm pcs pd pdt10 pdt11 pe pel pfd pfs pga pgd pgx phs pidav1 piz pk pkg pkk pkwv pkz pl10 pl4",
  "pla pma pmg pmp pms pmw pmx pna png pnx pr1 prg prs prt psb psb-scn psd psm pswj pt1 pti pwv px pxl pyinstaller",
  "qdo qlie qlie-script qnt qpk rad rbm rbp rbpack rc8 rct reallive reallive-seen reallive-voice red renpy",
  "renpy-rpy renpy-rpyc rgss rgss-marshal rgssad rha rio rip rlz rmt rpa rpgmvo rpgmvp rsg s25 s3m s5i saf sar sbi",
  "scp sdat sec4 sec5 sep5 sfg sg sgbpack sgf sgx siglus siglus-gameexe siglus-scene siglus-ss siglusengine skip",
  "smv snd snn snr softpal softpal-pac softpal-script spack spd spl sqz str sud sur swf swg sxstorage syg",
  "system-nnn systemnnn szs tac tad tan tb1 tcd tcd1 tcz texb tga tgf thp tic tiff tig til tim tim2 tlg tlz tpc32",
  "tpf tpgf tri tsz ttd tx uca ucg udf ug uk unh unity unity-dialogue unity-serialized unityfs unknown usf utage",
  "uwf vafs valkyria valkyria-script vaw vct vff vmd voc voi vpk vpk1 vwf vzy wa1 wa2 waf wag wape war wav way waz",
  "wbi wbm wbp wcg webp wgq whc wip wm2 wma wmk wpn wrg wsm0 wsm1 wsm2 wsm4 wst wv1 wv3 wv5 wvb wvx wwa xfl xl24",
  "xm xmg xp3 xpk xtx ycg ydg yga ygp yk ykc ykg ypf ysk ystb yuris zaw zbm zip zit zlk",
].join(" ").split(" "));
const submissionPreflightFacts = {
  "submissionPreflight.stage": ["payload", "serialization", "validation"],
  "submissionPreflight.rule": ["size-limit", "signature-content", "single-token", "private-value", "text-safety", "hex-format", "schema"],
  "submissionPreflight.field": ["magicHex", "companionHints", "name", "engineId", "lineageId", "extensions",
    "algorithmNotes", "summary", "readerRoute", "declarativeSpec", "readerRoute.payloadXorHex",
    "declarativeSpec.payloadXorHex", "declarativeSpec.directoryXorHex",
    "declarativeSpec.specVersion", "declarativeSpec.directoryTransforms", "declarativeSpec.directoryResetPerEntry",
    "declarativeSpec.payloadTransforms", "declarativeSpec.compressionParameters",
    "magicAnchor", "magicOffset",
    "executionKind", "recipe", "envelope"],
};
const privateIssueShape = /(?<![0-9a-f])[0-9a-f]{32}(?![0-9a-f])|[＠@][\p{L}\p{N}_]|[：:，,；;（【“‘＝=](?:\.{0,2}|~)[\\/]\S|[\p{L}\p{N}_.-]\\[\p{L}\p{N}_.-]|[\p{L}\p{N}_.-]\/[\p{L}\p{N}_.-]{1,255}(?:\/|\.[a-z0-9]{1,16}(?![a-z0-9]))/iu;

function validFact(name, value, evidence) {
  if (Object.hasOwn(submissionPreflightFacts, name))
    return evidence.command === "local-engine propose" && evidence.origin === "imported" &&
      submissionPreflightFacts[name].includes(value);
  if (["readerId", "engine", "engineId"].includes(name)) return feedbackIds.has(value.toLowerCase());
  const count = /^(?:0|[1-9]\d{0,18})$/.test(value) &&
    (value.length < 19 || value <= "9223372036854775807");
  if (name === "decode.inputBytes" || name === "decode.outputCount") return count;
  if (name === "decode.framed") return value === "true" || value === "false";
  if (name === "decode.format") return /^(?:auto|legacy|png|tlg|pgd|g00|psb|nwa|fsb5|webp|zlib|deflate|zstd|lz4|lzss|crilayla)$/.test(value);
  if (name.startsWith("resources.")) return Object.hasOwn(resourceLabels, name.slice(10)) && count;
  if (/^container[1-3]\.extension$/.test(name)) return containerExtension.test(value);
  if (/^protected[1-3]\.extension$/.test(name)) return resourceExtension.test(value);
  if (/^(?:container[1-3]\.(?:packageCount|unexportedEntries|unreadablePackages)|protected[1-3]\.unverified)$/.test(name))
    return count;
  const row = sourceKey.exec(name);
  if (!row) return factNames.has(name) || coverageFacts.has(name);
  if (["format", "reader", "engineId"].includes(row[2])) {
    if (row[1].startsWith("entry") && evidence.facts.some(f => f?.name === row[1] + ".role" && f.value === "extractor"))
      return row[2] === "format" ? value.length <= 32 && SEMVER_RE.test(value) :
        row[2] === "reader" && ["ingest", "extract", "diagnostic-attempt"].includes(value);
    return feedbackIds.has(value.toLowerCase());
  }
  if (["hasWarning", "looksLikeText"].includes(row[2])) return value === "true" || value === "false";
  if (["sampled", "verified", "verifiedContent"].includes(row[2])) return count;
  return rowFacts.has(row[2]) || coverageFacts.has(row[2]);
}

function onlyFields(value, names) {
  return value && typeof value === "object" && !Array.isArray(value)
    && Object.keys(value).every(name => names.includes(name));
}

function validIssueProposal(event) {
  const p = event.payload;
  if (event.submissionMode !== "manual" || event.userNote != null ||
      !/^(?:Windows|Linux|macOS|Other) \d+\.\d+(?:\.\d+)?$/.test(event.osVersion) ||
      !onlyFields(p, ["schemaVersion", "proposalId", "revision", "evidence", "draft"]) ||
      p.schemaVersion !== 1 || typeof p.proposalId !== "string" || !/^[a-f0-9]{32}$/.test(p.proposalId) ||
      !Number.isSafeInteger(p.revision) || p.revision < 1) return false;

  const { draft, evidence } = p;
  if (!onlyFields(draft, issueFields) || !onlyFields(evidence,
      ["schemaVersion", "evidenceId", "command", "origin", "facts", "missing", "appVersion"]) ||
      evidence.schemaVersion !== 1 || !issueCommands.has(evidence.command) ||
      !["observed", "imported"].includes(evidence.origin) ||
      (evidence.appVersion != null && (typeof evidence.appVersion !== "string" || !SEMVER_RE.test(evidence.appVersion))) ||
      typeof evidence.evidenceId !== "string" || !SHA256_RE.test(evidence.evidenceId) ||
      evidence.evidenceId !== draft.evidenceId || !["bug", "compatibility", "feature"].includes(draft.category) ||
      !Array.isArray(evidence.facts) || evidence.facts.length < 1 || evidence.facts.length > 64 ||
      !Array.isArray(evidence.missing) || !evidence.missing.every(name =>
        ["appVersion", "assets", "reasonCode", "additionalFacts"].includes(name))) return false;
  for (const name of issueFields) {
    if (name === "evidenceRefs") continue;
    const text = draft[name];
    if (typeof text !== "string" || text.length > (draftLimit[name] ?? 64) || privateIssueText.test(text) ||
        privateIssueShape.test(text) ||
        (!["inference", "missingEvidence"].includes(name) && !text.trim())) return false;
  }
  const ids = new Set(), names = new Set();
  for (const fact of evidence.facts) {
    if (!onlyFields(fact, ["id", "name", "value"]) ||
        fact.id !== "E" + (ids.size + 1) ||
        typeof fact.name !== "string" || fact.name.length > 72 || names.has(fact.name) ||
        typeof fact.value !== "string" || !/^[\w.+-]{1,64}$/.test(fact.value) ||
        privateIssueText.test(fact.value) || privateIssueShape.test(fact.value) || !validFact(fact.name, fact.value, evidence)) return false;
    ids.add(fact.id);
    names.add(fact.name);
  }
  return Array.isArray(draft.evidenceRefs) && draft.evidenceRefs.length > 0 &&
    draft.evidenceRefs.every(id => ids.has(id)) && new Set(draft.evidenceRefs).size === draft.evidenceRefs.length;
}

const TOOL_FIELDS = ["id", "revision", "name", "category", "summary", "runtime", "usage", "lastVerifiedNote", "script", "dependencies"];
const TOOL_RETENTION = 30 * 24 * 60 * 60;
const TOOL_PRIVACY = [
  /[\x00-\x08\x0b\x0c\x0e-\x1f\x7f-\x9f\u202a-\u202e\u2066-\u2069]|[\ud800-\udfff]/u,
  /[a-z]:[\\/]|(?:^|[\s"'(=])(?:~\/|\/[^/\s]+\/|\\\\)|\/(?:Users|home)\/|(?:ghp|gho|ghu|ghs|ghr)_|github_pat_|\bsk-|\bBearer\s+|dpapi-hmac-sha256:/i,
  /(?:api[_-]?key|access[_-]?key|token|secret|pass(?:word|wd)|authorization|cookie|connectionstring)["']?\s*[:=]|-----BEGIN [^-\n]*PRIVATE KEY-----/i,
  /data:[^;\s]*;base64,|(?:\\x[0-9a-f]{2}){16,}|[a-z0-9+/]{512,}|[a-z0-9._%+-]{1,64}@[a-z0-9.-]+\.[a-z]{2,}/i,
];

function validCommunityTool(event) {
  const p = event.payload;
  const text = (value, max, allowEmpty = false) =>
    typeof value === "string" && value.length <= max && (allowEmpty || value.trim().length > 0)
    && !TOOL_PRIVACY.some(re => re.test(value));
  return event.submissionMode === "manual" && event.userNote == null
    && /^[a-f0-9]{64}$/.test(event.fingerprintHash) && event.eventId === event.fingerprintHash.slice(0, 32)
    && onlyFields(p, TOOL_FIELDS) && text(p.id, 128) && /^[a-z0-9][a-z0-9._-]*$/.test(p.id)
    && Number.isInteger(p.revision) && p.revision >= 1 && p.revision <= 2147483647
    && text(p.name, 256) && text(p.category, 128) && text(p.summary, 4096) && text(p.runtime, 128)
    && text(p.usage, 8192) && text(p.lastVerifiedNote, 4096, true) && text(p.script, MAX_BODY_BYTES)
    && Array.isArray(p.dependencies) && p.dependencies.length <= 64
    && p.dependencies.every(item => text(item, 256));
}

export function validateEvent(event) {
  if (event === null || typeof event !== "object" || Array.isArray(event)) {
    return { ok: false, code: "invalid_payload", message: "Body must be a JSON object." };
  }
  for (const key of Object.keys(event)) {
    if (!ALLOWED_TOP_LEVEL_KEYS.has(key)) {
      return { ok: false, code: "unknown_field", message: `Unexpected top-level field: ${key}` };
    }
  }
  if (event.schemaVersion !== 1) {
    return { ok: false, code: "unsupported_schema", message: "schemaVersion must be 1." };
  }
  if (typeof event.eventId !== "string" || !EVENT_ID_RE.test(event.eventId)) {
    return { ok: false, code: "invalid_event_id", message: "eventId must be a 32-hex ID or UUID." };
  }
  if (typeof event.kind !== "string" || !ALLOWED_KINDS.has(event.kind)) {
    return { ok: false, code: "invalid_kind", message: "Unsupported telemetry event kind." };
  }
  if (typeof event.appVersion !== "string" || event.appVersion.length > 32 || !SEMVER_RE.test(event.appVersion)) {
    return { ok: false, code: "invalid_app_version", message: "appVersion must be a valid SemVer string." };
  }
  if (typeof event.osVersion !== "string" || event.osVersion.length === 0 || event.osVersion.length > 64) {
    return { ok: false, code: "invalid_os_version", message: "osVersion must be a non-empty string up to 64 chars." };
  }
  if (typeof event.createdUtc !== "string" || !ISO_UTC_RE.test(event.createdUtc) || Number.isNaN(Date.parse(event.createdUtc))) {
    return { ok: false, code: "invalid_timestamp", message: "createdUtc must be an ISO-8601 UTC timestamp." };
  }
  if (typeof event.fingerprintHash !== "string" || !SHA256_RE.test(event.fingerprintHash)) {
    return { ok: false, code: "invalid_fingerprint", message: "fingerprintHash must be a 64-char SHA-256 hex digest." };
  }
  if (event.userNote !== undefined && event.userNote !== null) {
    if (typeof event.userNote !== "string" || event.userNote.length > MAX_USER_NOTE_LENGTH) {
      return { ok: false, code: "invalid_user_note", message: `userNote must be a string up to ${MAX_USER_NOTE_LENGTH} chars.` };
    }
  }
  if (event.submissionMode !== undefined && event.submissionMode !== null) {
    if (typeof event.submissionMode !== "string" || !ALLOWED_SUBMISSION_MODES.has(event.submissionMode)) {
      return { ok: false, code: "invalid_submission_mode", message: "submissionMode must be 'auto' or 'manual'." };
    }
  }
  if (event.payload === null || typeof event.payload !== "object" || Array.isArray(event.payload)) {
    return { ok: false, code: "invalid_payload", message: "payload must be a non-null JSON object." };
  }
  if (Object.keys(event.payload).length === 0) {
    return { ok: false, code: "empty_payload", message: "payload must not be empty." };
  }

  // Validate per-kind required structure
  const p = event.payload;
  if (event.kind === "community-tool") {
    if (!validCommunityTool(event))
      return { ok: false, code: "invalid_community_tool", message: "Expected a reviewed, private manual tool submission." };
  } else if (Object.hasOwn(p, "script")) {
    return { ok: false, code: "invalid_kind", message: "Tool scripts require a dedicated private submission." };
  } else if (event.kind === "issue-proposal") {
    if (!validIssueProposal(event))
      return { ok: false, code: "invalid_issue_proposal", message: "Expected a manual, redacted issue proposal and valid evidence references." };
  } else if (event.kind === "local-engine-recipe") {
    if (typeof p.name !== "string" || p.name.trim().length === 0 || p.name.length > 120) {
      return { ok: false, code: "invalid_recipe", message: "local-engine-recipe requires a valid name." };
    }
    if (typeof p.executionKind !== "string" || !["ai-recipe", "declarative-archive", "reader-route"].includes(p.executionKind)) {
      return { ok: false, code: "invalid_recipe", message: "local-engine-recipe requires a valid executionKind." };
    }
    for (const forbidden of ["sourcePackagePath", "boundProjectPath", "boundSourceRoot", "boundProjectId", "confirmSeal"]) {
      if (Object.prototype.hasOwnProperty.call(p, forbidden)) {
        return { ok: false, code: "redaction_violation", message: `Forbidden private field in recipe: ${forbidden}` };
      }
    }
  } else if (event.kind === "extract-failure") {
    if (typeof p.engineId !== "string" || p.engineId.trim().length === 0 || p.engineId.length > 64) {
      return { ok: false, code: "invalid_extract_failure", message: "extract-failure requires engineId." };
    }
    if (p.gameTitle !== undefined && p.gameTitle !== null && (typeof p.gameTitle !== "string" || p.gameTitle.length > 120)) {
      return { ok: false, code: "invalid_extract_failure", message: "gameTitle must be a string up to 120 chars." };
    }
  } else if (event.kind === "unknown-engine") {
    if (p.extensionCounts !== undefined && (p.extensionCounts === null || typeof p.extensionCounts !== "object" || Array.isArray(p.extensionCounts))) {
      return { ok: false, code: "invalid_unknown_engine", message: "extensionCounts must be an object." };
    }
    if (p.gameTitle !== undefined && p.gameTitle !== null && (typeof p.gameTitle !== "string" || p.gameTitle.length > 120)) {
      return { ok: false, code: "invalid_unknown_engine", message: "gameTitle must be a string up to 120 chars." };
    }
  }

  const safetyError = inspectJsonSafety(event);
  if (safetyError) {
    return { ok: false, ...safetyError };
  }
  return { ok: true };
}

async function sha256Hex(input) {
  const bytes = new TextEncoder().encode(input);
  const digest = await crypto.subtle.digest("SHA-256", bytes);
  return Array.from(new Uint8Array(digest), (b) => b.toString(16).padStart(2, "0")).join("");
}

async function checkRateLimit(kv, clientIp, salt, nowMs) {
  const ipHash = (await sha256Hex(`${clientIp}:${salt}`)).slice(0, 24);
  const hourBucket = Math.floor(nowMs / 3600000);
  const dayBucket = Math.floor(nowMs / 86400000);
  const hourKey = `rl:h:${hourBucket}:${ipHash}`;
  const dayKey = `rl:d:${dayBucket}:${ipHash}`;

  const [hourRaw, dayRaw] = await Promise.all([kv.get(hourKey), kv.get(dayKey)]);
  const hourCount = hourRaw ? Number.parseInt(hourRaw, 10) || 0 : 0;
  const dayCount = dayRaw ? Number.parseInt(dayRaw, 10) || 0 : 0;

  if (hourCount >= HOURLY_IP_LIMIT) {
    return { allowed: false, retryAfter: 3600 - (Math.floor(nowMs / 1000) % 3600) };
  }
  if (dayCount >= DAILY_IP_LIMIT) {
    return { allowed: false, retryAfter: 86400 - (Math.floor(nowMs / 1000) % 86400) };
  }

  await Promise.all([
    kv.put(hourKey, String(hourCount + 1), { expirationTtl: 3900 }),
    kv.put(dayKey, String(dayCount + 1), { expirationTtl: 90000 }),
  ]);
  return { allowed: true };
}

async function checkGlobalAutoIssueQuota(kv, nowMs) {
  const dayBucket = Math.floor(nowMs / 86400000);
  const key = `gl:auto:d:${dayBucket}`;
  const raw = await kv.get(key);
  const count = raw ? Number.parseInt(raw, 10) || 0 : 0;
  if (count >= GLOBAL_DAILY_AUTO_NEW_ISSUES_LIMIT) {
    return { allowed: false, key, count, retryAfter: 86400 - (Math.floor(nowMs / 1000) % 86400) };
  }
  return { allowed: true, key, count };
}

export function shouldPostMilestoneComment(count, isNewVersion) {
  if (isNewVersion) return true;
  if (count === 5 || count === 10 || count === 25 || count === 50 || count === 100) return true;
  return count > 100 && count % 100 === 0;
}

function escapeMarkdownInline(text) {
  return String(text ?? "").replace(/[`\r\n]/g, " ").trim().slice(0, 120);
}

function buildIssueTitle(event) {
  const fpShort = event.fingerprintHash.slice(0, 10).toLowerCase();
  const p = event.payload;
  if (event.kind === "issue-proposal") {
    const title = escapeMarkdownInline(p.draft.title).replace(/@/g, "＠");
    return `[BlueBox · ${p.draft.category} · ${p.evidence.command} · ${p.evidence.appVersion ?? "版本未知"}] ${title} [${fpShort}]`;
  }
  const titleSuffix = typeof p.gameTitle === "string" && p.gameTitle.trim().length > 0
    ? ` · ${escapeMarkdownInline(p.gameTitle)}`
    : "";
  if (event.kind === "local-engine-recipe") {
    const name = escapeMarkdownInline(p.name || p.engineId || "unnamed");
    return `[Recipe] ${name} (${p.executionKind}) [${fpShort}]`;
  }
  if (event.kind === "extract-failure") {
    const eng = escapeMarkdownInline(p.engineId || "unknown");
    const fmt = p.format ? ` / ${escapeMarkdownInline(p.format)}` : "";
    const reason = p.errorCategory ? ` · ${escapeMarkdownInline(p.errorCategory)}` : "";
    return `[Extract Failure] ${eng}${fmt}${reason}${titleSuffix} [${fpShort}]`;
  }
  const exts = p.extensionCounts && typeof p.extensionCounts === "object"
    ? Object.keys(p.extensionCounts).slice(0, 4).join(", ")
    : "unknown";
  const runtime = Array.isArray(p.runtimeHints) && p.runtimeHints.length > 0
    ? ` · ${escapeMarkdownInline(p.runtimeHints[0])}`
    : "";
  return `[Unknown Engine] ${escapeMarkdownInline(exts)}${runtime}${titleSuffix} [${fpShort}]`;
}

function resolveSubmissionMode(event) {
  if (event.submissionMode === "auto" || event.submissionMode === "manual") {
    return event.submissionMode;
  }
  if (event.kind === "local-engine-recipe") return "manual";
  if (event.kind === "extract-failure") return "auto";
  return typeof event.userNote === "string" && event.userNote.trim().length > 0 ? "manual" : "auto";
}

function formatMarkdownBlock(text) {
  return String(text ?? "").trim().replace(/\r\n/g, "\n").replace(/```/g, "'''");
}

const categoryLabels = { bug: "软件缺陷", compatibility: "兼容性", feature: "功能需求" };
const coverageLabels = {
  "coverage.primaryGaps": "主体缺口", "coverage.primary": "主体来源", "coverage.unknown": "用途待核",
  "coverage.auxiliary": "辅助来源", "coverage.temporary": "临时来源", "coverage.zeroExports": "零导出来源",
  "coverage.unreadablePrimary": "主体不可读", "coverage.recognizedArchives": "已识别归档",
};
const rowLabels = {
  index: "入口索引", duplicateOf: "重复入口指向", extension: "扩展名", format: "格式", sourceRole: "角色",
  engineId: "引擎", reader: "读取器", diagnosticCode: "诊断码", reasonCode: "原因码", fileSize: "字节数",
  isPe: "PE", looksLikeText: "疑似文本", directoryReadable: "目录可读", directoryEntries: "目录项",
  attempted: "尝试导出", exported: "导出", exportedContent: "内容导出", unexported: "未导出",
  rejectedEntries: "拒绝", existingNotVerified: "已有未验", hasWarning: "包内警告",
  sampled: "抽验", verified: "通过", verifiedContent: "主体通过", "xp3.status": "配置状态",
  "xp3.protectedEntries": "受保护条目", "xp3.voteSamples": "配置抽验", "xp3.matchingSamples": "匹配",
  existsOnDisk: "磁盘存在", availability: "可用状态", canStart: "可启动", ...coverageLabels,
};

function displayFact(key, value) {
  if (value === "null") return "空值";
  if (key === "hasWarning") return value === "true" ? "有" : "无";
  if (value === "true" || value === "false") return value === "true" ? "是" : "否";
  if (key === "sourceRole") {
    const role = new Map([["primary", "主体"], ["unknown", "用途待核"], ["temporary", "临时"], ["auxiliary", "辅助"]]);
    return role.get(value) ?? value;
  }
  return value;
}

// Do not reconstruct totals from a truncated set of rows. Each displayed value comes from one reported fact.
function compactRefs(ids) {
  const numbers = ids.map(id => Number(id.slice(1))).sort((a, b) => a - b);
  const result = [];
  for (let i = 0; i < numbers.length; i++) {
    const start = numbers[i];
    while (numbers[i + 1] === numbers[i] + 1) i++;
    result.push("E" + start + (numbers[i] === start ? "" : "–E" + numbers[i]));
  }
  return result.join("、");
}

function diagnosticLines(evidence) {
  const lines = [], groups = new Map(), facts = new Map();
  for (const f of evidence.facts) {
    const row = sourceKey.exec(f.name) ?? /^((?:container|protected)[1-3])\.(.+)$/.exec(f.name);
    if (!row) { facts.set(f.name, f); continue; }
    if (!groups.has(row[1])) groups.set(row[1], new Map());
    groups.get(row[1]).set(row[2], f);
  }
  function section(label, fields, source = facts, prefix = "") {
    const parts = [], refs = [];
    const scan = evidence.command === "scan";
    const attempted = source.get("attempted")?.value;
    const noExport = attempted === "false" || (scan && attempted !== "true");
    if (scan && attempted == null && source.has("directoryEntries") && !prefix)
      parts.push("扫描未确认导出状态");
    for (const [key, name] of Object.entries(fields)) {
      const fact = source.get(prefix + key);
      if (!fact) continue;
      if (noExport && ["exported", "exportedContent", "unexported", "unexportedEntries", "existingNotVerified"].includes(key)) continue;
      if (scan && ["coverage.primaryGaps", "coverage.zeroExports"].includes(key)) continue;
      refs.push(fact.id);
      if (key === "attempted" && fact.value === "false") parts.push("未尝试导出");
      else parts.push(name + " " + displayFact(key, fact.value));
    }
    if (parts.length) lines.push("- **" + label + "**　" + parts.join(" · ") + " 〔" + compactRefs(refs) + "〕");
  }
  section("执行", {exitCode:"退出码", ok:"报告成功标记", outcome:"结果", stage:"阶段", reasonCode:"原因码",
    "error.type":"异常类型", "error.code":"错误码", preflightCode:"预检码", warningCount:"报告警告数"});
  section("入口", {engine:"引擎", engineId:"引擎编号", readerId:"读取器", mode:"模式", filesVisited:"遍历文件",
    accessFailures:"访问失败", skippedDirectories:"跳过目录", truncated:"扫描截断", probeLimited:"探测受限", depthLimited:"深度受限"});
  section("产物", {assets:"资源记录", lines:"文本行", diagnosticOnly:"仅诊断", projectCount:"项目数",
    registered:"登记成功", alreadyRegistered:"原已登记", "registration.registered":"登记成功", "registration.alreadyRegistered":"原已登记"});
  section("覆盖", coverageLabels);
  section("封包统计", {totalPackages:"来源合计", mainPackages:"非临时来源", unreadablePackages:"不可读",
    directoryEntries:"目录项", exportedContent:"内容导出", unexportedEntries:"未导出", rejectedEntries:"拒绝",
    partialDirectories:"部分目录"}, facts, "packages.");
  section("资源分类", resourceLabels, facts, "resources.");
  for (const [prefix, group] of groups) {
    if (prefix.startsWith("container")) section("容器缺口", {extension:"扩展名", packageCount:"包数",
      unexportedEntries:"未导出", unreadablePackages:"不可读"}, group);
    else if (prefix.startsWith("protected")) section("受保护条目", {extension:"扩展名", unverified:"未验证"}, group);
    else {
      const label = prefix.replace(/^candidate(\d+)\./, "候选 $1 · ").replace(/source(\d+)$/, "来源 $1")
        .replace(/^package(\d+)$/, "封包 $1").replace(/^entry(\d+)$/, "入口记录 $1").replace(/^project(\d+)$/, "项目 $1");
      section(label, rowLabels, group);
    }
  }
  if (evidence.missing.includes("additionalFacts")) lines.push("- **明细已截断**　只展示保留的事实，不能据此汇总全项目。");
  if (["extract", "diagnose", "scan"].includes(evidence.command)) {
    const sampled = [...groups.values()].some(group => group.has("sampled"));
    lines.push("", sampled ? "抽验只覆盖所列样本。资源是否可用，另看打开、解码或解析的实测结果。" :
      "报告未提供资源抽验结果。目录可读、已导出或已有记录均不能单独证明资源可用。");
  }
  return lines;
}

function buildProposalBody(event) {
  const { draft, evidence, proposalId, revision } = event.payload;
  const lines = [
    "## 蓝匣问题提案 · " + categoryLabels[draft.category],
    "",
    "- 故障版本 " + (evidence.appVersion ?? "未知") + " · 操作 `" + evidence.command + "` · " +
      (evidence.origin === "observed" ? "本次观测" : "导入报告"),
  ];
  // Only plain prose is quoted. Fall back to a literal block for Markdown, commands and long input.
  function field(label, text) {
    if (!text?.trim()) return;
    const value = text.trim().replace(/\r\n?/g, "\n").replace(/`/g, "｀");
    lines.push("", "**" + label + "**", "");
    if (/[\\#@<>&*_[\]~|!｀]|[a-z]\.[a-z]|^\s*(?:[-+>]|\d+[.)])\s/im.test(value) || value.split("\n").length > 24)
      lines.push("```text", value, "```");
    else lines.push("> " + value.replace(/\n/g, "  \n> "));
  }
  field("问题", draft.title);
  field("实际结果与验证", draft.actual);
  field("影响范围", draft.impact);
  const diagnostics = diagnosticLines(evidence);
  if (diagnostics.length) lines.push("", "### 报告事实", "", ...diagnostics);
  lines.push("", "### 最小复现与对照");
  field("环境、步骤与参数", draft.reproduction);
  field("预期行为与对照", draft.expected);
  lines.push("", "### 修复验收");
  field("建议改动", draft.proposedChange);
  field("通过条件", draft.acceptance);
  field("推断（未证实）", draft.inference);
  field("待补证据", draft.missingEvidence);
  const missing = { appVersion: "故障版本", assets: "有效的资源记录数", reasonCode: "原因码", additionalFacts: "其余明细（已截断）" };
  if (evidence.missing.length) lines.push("", "报告未提供　" + evidence.missing.map(key => missing[key]).join("、"));
  lines.push("", "### 证据索引", "",
    "- 发送端 " + event.appVersion + " · " + event.osVersion + " · 投递预览时间 " + event.createdUtc,
    "- 提案编号 " + proposalId + " · 修订 " + revision + " · 事件编号 " + event.eventId,
    "- 证据编号 " + evidence.evidenceId,
    "- 提交方引用 " + draft.evidenceRefs.join("、"),
    "", "```text", ...evidence.facts.map(f => f.id + "  " + f.name + " = " + f.value), "```");
  return lines.join("\n");
}

function buildIssueBody(event) {
  if (event.kind === "issue-proposal") return buildProposalBody(event);
  const p = event.payload || {};
  const sourceMode = resolveSubmissionMode(event);
  const gameTitle = typeof p.gameTitle === "string" && p.gameTitle.trim().length > 0
    ? escapeMarkdownInline(p.gameTitle)
    : null;
  const lines = [
    `## BlueBox Telemetry Report (\`${event.kind}\`)`,
    "",
    "| Field | Value |",
    "| --- | --- |",
    `| Event Kind | \`${event.kind}\` |`,
    `| Source | \`${sourceMode}\` (${sourceMode === "manual" ? "用户提交" : "自动采集"}) |`,
    ...(gameTitle ? [`| Game Title | \`${gameTitle}\` |`] : []),
    `| Fingerprint | \`${event.fingerprintHash.toLowerCase()}\` |`,
    `| App Version | \`${event.appVersion}\` |`,
    `| OS | \`${escapeMarkdownInline(event.osVersion)}\` |`,
    `| First Seen (UTC) | \`${event.createdUtc}\` |`,
  ];
  if (event.kind === "local-engine-recipe") {
    if (typeof p.engineId === "string" && p.engineId.trim()) lines.push(`| Engine ID | \`${escapeMarkdownInline(p.engineId)}\` |`);
    if (typeof p.lineageId === "string" && p.lineageId.trim()) {
      const rev = Number.isInteger(p.revision) ? ` · v${p.revision}` : "";
      lines.push(`| Lineage | \`${escapeMarkdownInline(p.lineageId)}${rev}\` |`);
    }
    if (typeof p.executionKind === "string" && p.executionKind.trim()) lines.push(`| Execution Kind | \`${escapeMarkdownInline(p.executionKind)}\` |`);
    if (Array.isArray(p.extensions) && p.extensions.length > 0) {
      lines.push(`| Extensions | ${p.extensions.map((e) => `\`${escapeMarkdownInline(e)}\``).join(", ")} |`);
    }
    if (typeof p.magicHex === "string" && p.magicHex.trim()) {
      const anchor = typeof p.magicAnchor === "string" && p.magicAnchor.trim() ? escapeMarkdownInline(p.magicAnchor) : "head";
      const offset = Number.isInteger(p.magicOffset) ? p.magicOffset : 0;
      lines.push(`| Magic | \`${anchor}+${offset}\` · \`${escapeMarkdownInline(p.magicHex)}\` |`);
    }
    if (Array.isArray(p.companionHints) && p.companionHints.length > 0) {
      lines.push(`| Companion Hints | ${p.companionHints.map((c) => `\`${escapeMarkdownInline(c)}\``).join(", ")} |`);
    }
    if (typeof p.summary === "string" && p.summary.trim().length > 0) {
      lines.push("", "### Recipe Summary", "", formatMarkdownBlock(p.summary));
    }
    if (typeof p.algorithmNotes === "string" && p.algorithmNotes.trim().length > 0) {
      lines.push("", "### Algorithm Notes", "", formatMarkdownBlock(p.algorithmNotes));
    }
  }
  if (event.userNote && event.userNote.trim().length > 0) {
    lines.push("", "### User Note", "", "> " + event.userNote.trim().replace(/\r?\n/g, "\n> "));
  }
  lines.push(
    "",
    "### Sanitized Technical Payload",
    "",
    "```json",
    JSON.stringify(event.payload, null, 2),
    "```",
    "",
    "_Auto-relayed by BlueBox Cloudflare Telemetry Worker. Local paths, usernames, credentials, and copyrighted assets are excluded._"
  );
  return lines.join("\n");
}

function buildLabels(event) {
  const labels = ["telemetry", event.kind, `source:${resolveSubmissionMode(event)}`, `v${event.appVersion}`];
  if (event.kind === "local-engine-recipe" && typeof event.payload.executionKind === "string") {
    labels.push(event.payload.executionKind);
  }
  return labels;
}

async function githubRequest(fetchImpl, token, path, body) {
  const response = await fetchImpl(`https://api.github.com${path}`, {
    method: body === undefined ? "GET" : "POST",
    headers: {
      authorization: `Bearer ${token}`,
      accept: "application/vnd.github+json",
      "x-github-api-version": "2022-11-28",
      "user-agent": "BlueBox-Telemetry-Worker/1.0",
      "content-type": "application/json; charset=utf-8",
    },
    body: JSON.stringify(body),
  });
  const text = await response.text();
  let data = null;
  try { data = text ? JSON.parse(text) : null; } catch { data = null; }
  return { ok: response.ok, status: response.status, data };
}

export async function handleRequest(request, env, ctx, fetchImpl = fetch) {
  const url = new URL(request.url);
  const repo = typeof env.GITHUB_REPO === "string" ? env.GITHUB_REPO.trim() : "";

  if (request.method === "GET" && url.pathname === "/health") {
    const githubConfigured = Boolean(env.GITHUB_TOKEN && REPO_RE.test(repo));
    const kvConfigured = typeof env.BLUEBOX_TELEMETRY_KV?.get === "function" && typeof env.BLUEBOX_TELEMETRY_KV?.put === "function";
    return jsonResponse({
      ok: githubConfigured && kvConfigured,
      service: "bluebox-telemetry",
      supportedKinds: [...ALLOWED_KINDS],
      privateToolReview: kvConfigured,
      issueEvidenceVersion: 2,
      decodeIssues: true,
      submissionPreflightFacts: true,
      recipeReceipts: githubConfigured && kvConfigured,
      schemaVersion: 1,
      githubConfigured,
      kvConfigured,
      repo: REPO_RE.test(repo) ? repo : null,
    });
  }

  if (request.method !== "POST" || url.pathname !== "/v1/events") {
    return jsonResponse({ ok: false, code: "not_found", message: "Use POST /v1/events or GET /health." }, 404);
  }

  const contentType = (request.headers.get("content-type") || "").toLowerCase();
  if (!contentType.includes("application/json")) {
    return jsonResponse({ ok: false, code: "unsupported_media_type", message: "Content-Type must be application/json." }, 415);
  }

  const read = await readBoundedText(request, MAX_BODY_BYTES);
  if (!read.ok) {
    return jsonResponse({ ok: false, code: read.code, message: read.message }, read.status);
  }

  let event;
  try {
    event = JSON.parse(read.text);
  } catch {
    return jsonResponse({ ok: false, code: "invalid_json", message: "Malformed JSON body." }, 400);
  }

  const validation = validateEvent(event);
  if (!validation.ok) {
    console.log(JSON.stringify({ level: "warn", event: "validation_rejected", code: validation.code }));
    return jsonResponse({ ok: false, code: validation.code, message: validation.message }, 400);
  }

  if (!env.BLUEBOX_TELEMETRY_KV) {
    return jsonResponse({ ok: false, code: "kv_not_bound", message: "KV namespace is not configured." }, 503);
  }

  const clientIp = request.headers.get("cf-connecting-ip") || "unknown";
  const rate = await checkRateLimit(env.BLUEBOX_TELEMETRY_KV, clientIp, env.RATE_SALT || "bluebox-v1", Date.now());
  if (!rate.allowed) {
    console.log(JSON.stringify({ level: "warn", event: "rate_limited", kind: event.kind }));
    return jsonResponse(
      { ok: false, code: "rate_limited", message: "Too many telemetry submissions. Try again later." },
      429,
      { "retry-after": String(rate.retryAfter) }
    );
  }

  if (event.kind === "community-tool")
    return receivePrivateTool(event, env.BLUEBOX_TELEMETRY_KV);
  const recipe = event.kind === "local-engine-recipe";
  if (!recipe && event.kind !== "issue-proposal") return deliverEvent(event, repo, env, fetchImpl);
  // Both keys must serialize: one retry ID may arrive with two different fingerprints.
  // Lock in one order, within this isolate only. Persisted receipts cover later retries.
  return serializeProposal(repo + ":event:" + event.eventId.toLowerCase(), () =>
    serializeProposal(repo + ":fp:" + event.fingerprintHash.toLowerCase(), () =>
      recipe ? deliverRecipe(event, repo, env, fetchImpl) : deliverEvent(event, repo, env, fetchImpl)));
}

const proposalWrites = new Map();

async function serializeProposal(key, work) {
  const prior = proposalWrites.get(key) ?? Promise.resolve();
  const write = prior.catch(() => {}).then(work);
  proposalWrites.set(key, write);
  try { return await write; }
  finally { if (proposalWrites.get(key) === write) proposalWrites.delete(key); }
}

function validNumber(value) {
  return Number.isSafeInteger(value) && value > 0;
}

// A timed-out POST might already have succeeded. On retry, search only this issue's
// comments (or recently updated issues for creation). Never retry a write on an
// incomplete or malformed listing. The nonce is random, not a user identifier.
async function recoverRecipeWrite(github, path, pending, marker) {
  const since = encodeURIComponent(pending.since);
  for (let page = 1; page <= 5; page++) {
    const query = (pending.issueNumber ? "" : "state=all&") + "since=" + since + "&per_page=100&page=" + page;
    const result = await github(path + "?" + query);
    if (!result.ok || !Array.isArray(result.data)) throw new Error("Incomplete upstream receipt list.");
    for (const item of result.data) {
      if (!validNumber(pending.issueNumber ? item?.id : item?.number) || typeof item.body !== "string")
        throw new Error("Malformed upstream receipt.");
      if (item.body.startsWith(marker)) return item;
    }
    if (result.data.length < 100) return null;
  }
  throw new Error("Upstream receipt list too large.");
}

// Keep registration, upstream confirmation and the final receipt separate. The
// pending journal deliberately stores no text: only the approved client may retry.
async function deliverRecipe(event, repo, env, fetchImpl) {
  const kv = env.BLUEBOX_TELEMETRY_KV;
  const eventId = event.eventId.toLowerCase();
  const eventDigest = await sha256Hex(JSON.stringify(event));
  const receiptKey = "recipe:" + eventId;
  const fpKey = "fp:local-engine-recipe:" + event.fingerprintHash.toLowerCase();
  const ttl = { expirationTtl: EVENT_DEDUPE_TTL_SECONDS };
  const failure = (code, status = 503) => jsonResponse({ ok: false, code }, status);
  const success = (status, issueNumber, count) =>
    jsonResponse({ ok: true, status, issueNumber, count, eventId: event.eventId }, 202);
  if (!env.GITHUB_TOKEN || !REPO_RE.test(repo)) return failure("relay_not_configured");
  const github = (path, body) => githubRequest(fetchImpl, env.GITHUB_TOKEN, path, body);
  try {
    const saved = await kv.get(receiptKey, "json");
    if (saved) {
      if (saved.eventDigest !== eventDigest) return failure("event_content_changed", 409);
      if (!validNumber(saved.issueNumber) || !validNumber(saved.count)) return failure("invalid_receipt");
      return success("deduplicated", saved.issueNumber, saved.count);
    }
    // Prior prototypes issued unbound receipts, even on failed comments. Neither
    // acknowledge those as confirmed nor blindly send a possible duplicate.
    if (await kv.get("evt:" + eventId)) return failure("legacy_receipt_unconfirmed", 409);
    const fp = await kv.get(fpKey, "json");
    if (fp && (!validNumber(fp.issueNumber) || !validNumber(fp.count))) return failure("invalid_receipt");
    const prior = fp?.recipeReceipts?.find(r => r.digest === eventDigest);
    if (prior) {
      if (!validNumber(prior.count)) return failure("invalid_receipt");
      await kv.put(receiptKey, JSON.stringify({ eventDigest, issueNumber: fp.issueNumber, count: prior.count }), ttl);
      return success("deduplicated", fp.issueNumber, prior.count);
    }

    const journalKey = receiptKey + ":pending";
    let pending = await kv.get(journalKey, "json");
    const retry = Boolean(pending);
    if (!pending) {
      pending = { eventDigest, issueNumber: fp?.issueNumber ?? null, nonce: crypto.randomUUID(),
        since: new Date(Date.now() - 60000).toISOString() };
      await kv.put(journalKey, JSON.stringify(pending), ttl);
    }
    if (pending.eventDigest !== eventDigest) return failure("event_content_changed", 409);
    if (pending.issueNumber !== (fp?.issueNumber ?? null) || !pending.nonce) return failure("recipe_target_changed");
    const marker = "<!-- bluebox-recipe:" + pending.nonce + " -->";
    const base = "/repos/" + repo + "/issues";
    const path = fp ? base + "/" + fp.issueNumber + "/comments" : base;
    let sent = await kv.get(receiptKey + ":posted", "json");
    if (!sent) {
      let upstream = retry ? await recoverRecipeWrite(github, path, pending, marker) : null;
      if (!upstream) {
        const body = marker + "\n" + buildIssueBody(event);
        const result = await github(path, fp ? { body } : { title: buildIssueTitle(event), body, labels: buildLabels(event) });
        if (result.status === 429) return jsonResponse({ ok: false, code: "upstream_rate_limited" }, 429, { "retry-after": "60" });
        if (!result.ok) return failure("recipe_delivery_pending", 502);
        upstream = result.data;
      }
      sent = { eventDigest, issueNumber: fp?.issueNumber ?? upstream?.number, commentId: fp ? upstream?.id : null };
      if (!validNumber(sent.issueNumber) || fp && !validNumber(sent.commentId)) return failure("recipe_delivery_pending", 502);
      await kv.put(receiptKey + ":posted", JSON.stringify(sent), ttl);
    }
    if (sent.eventDigest !== eventDigest || !validNumber(sent.issueNumber) ||
        fp && (sent.issueNumber !== fp.issueNumber || !validNumber(sent.commentId))) return failure("invalid_receipt");
    const count = (fp?.count ?? 0) + 1;
    const record = {
      ...fp, issueNumber: sent.issueNumber, count, lastCommentedCount: count,
      firstSeenUtc: fp?.firstSeenUtc ?? event.createdUtc, lastSeenUtc: new Date().toISOString(),
      versions: [...new Set([...(fp?.versions ?? []), event.appVersion])].slice(-32),
      titles: fp?.titles ?? [], sources: ["manual"],
      recipeReceipts: [...(fp?.recipeReceipts ?? []), { digest: eventDigest, count }].slice(-64),
    };
    await kv.put(fpKey, JSON.stringify(record));
    await kv.put(receiptKey, JSON.stringify({ eventDigest, issueNumber: sent.issueNumber, count }), ttl);
    return success(fp ? "aggregated" : "created", sent.issueNumber, count);
  } catch {
    return failure("recipe_delivery_pending");
  }
}

// Content addressing keeps retries (including simultaneous writes by separate isolates)
// on one private record. No public read route, GitHub request, script execution or logging.
async function receivePrivateTool(event, kv) {
  const p = event.payload;
  const fields = TOOL_FIELDS.slice(0, -1).map(name => String(p[name]));
  const hash = await sha256Hex(["community-tool", ...fields, ...p.dependencies].join("\0"));
  if (event.fingerprintHash !== hash)
    return jsonResponse({ ok: false, code: "tool_content_changed" }, 400);
  const key = "review:community-tool:v1:" + hash;
  return serializeProposal(key, async () => {
    try {
      const seen = await kv.get(key);
      if (seen == null) {
        const payload = Object.fromEntries(TOOL_FIELDS.map(name => [name, p[name]]));
        await kv.put(key, JSON.stringify({ kind: event.kind, eventId: event.eventId, fingerprintHash: hash,
          receivedUtc: new Date().toISOString(), appVersion: event.appVersion, payload }), { expirationTtl: TOOL_RETENTION });
      }
      return jsonResponse({ ok: true, status: seen == null ? "accepted" : "deduplicated",
        eventId: event.eventId, review: "private" }, 202);
    } catch {
      return jsonResponse({ ok: false, code: "tool_review_unavailable" }, 503);
    }
  });
}

async function deliverEvent(event, repo, env, fetchImpl) {
  if (event.kind === "community-tool") return jsonResponse({ ok: false, code: "private_only" }, 400);
  const isProposal = event.kind === "issue-proposal";
  const eventId = event.eventId.toLowerCase();
  const fpHash = event.fingerprintHash.toLowerCase();
  const eventKey = isProposal ? `proposal:${eventId}` : `evt:${eventId}`;
  const eventDigest = isProposal ? await sha256Hex(JSON.stringify(event)) : undefined;
  const receipt = (issueNumber, count) => JSON.stringify({ issueNumber, count, eventDigest });
  const existingEvent = await env.BLUEBOX_TELEMETRY_KV.get(eventKey, "json");
  if (existingEvent) {
    if (isProposal && !validNumber(existingEvent.issueNumber))
      return jsonResponse({ ok: false, code: "invalid_receipt", message: "Stored issue receipt needs verification." }, 503);
    if (isProposal && existingEvent.eventDigest !== eventDigest)
      return jsonResponse({ ok: false, code: "event_content_changed", message: "Event ID already in use." }, 409);
    return jsonResponse({
      ok: true,
      status: "deduplicated",
      issueNumber: existingEvent.issueNumber ?? null,
      count: existingEvent.count ?? 1,
    }, 202);
  }

  if (!env.GITHUB_TOKEN || !REPO_RE.test(repo)) {
    console.log(JSON.stringify({ level: "error", event: "github_not_configured" }));
    return jsonResponse({ ok: false, code: "relay_not_configured", message: "Relay upstream secret is not configured yet." }, 503);
  }

  const fpKey = `fp:${event.kind}:${fpHash}`;
  const existingFp = await env.BLUEBOX_TELEMETRY_KV.get(fpKey, "json");
  const nowIso = new Date().toISOString();
  const sourceMode = resolveSubmissionMode(event);

  if (isProposal && existingFp && !validNumber(existingFp.issueNumber))
    return jsonResponse({ ok: false, code: "invalid_receipt", message: "Stored issue reference needs verification." }, 503);
  if (!existingFp || !existingFp.issueNumber) {
    let autoQuota = null;
    if (sourceMode === "auto") {
      autoQuota = await checkGlobalAutoIssueQuota(env.BLUEBOX_TELEMETRY_KV, Date.now());
      if (!autoQuota.allowed) {
        console.log(JSON.stringify({ level: "info", event: "global_auto_quota_reached", kind: event.kind, count: autoQuota.count }));
        return jsonResponse(
          { ok: false, code: "global_auto_quota_reached", message: "Global daily automatic issue quota reached." },
          429,
          { "retry-after": String(autoQuota.retryAfter) }
        );
      }
    }
    const createRes = await githubRequest(fetchImpl, env.GITHUB_TOKEN, `/repos/${repo}/issues`, {
      title: buildIssueTitle(event),
      body: buildIssueBody(event),
      labels: buildLabels(event),
    });
    if (!createRes.ok || !validNumber(createRes.data?.number)) {
      console.log(JSON.stringify({ level: "error", event: "github_create_failed", status: createRes.status }));
      return jsonResponse({ ok: false, code: "upstream_error", message: "Failed to record telemetry upstream." }, 502);
    }
    const issueNumber = createRes.data.number;
    const initialTitle = typeof event.payload?.gameTitle === "string" && event.payload.gameTitle.trim().length > 0
      ? escapeMarkdownInline(event.payload.gameTitle)
      : null;
    const fpRecord = {
      issueNumber,
      count: 1,
      firstSeenUtc: event.createdUtc,
      lastSeenUtc: nowIso,
      versions: [event.appVersion],
      titles: initialTitle ? [initialTitle] : [],
      sources: [sourceMode],
      lastCommentedCount: 1,
    };
    const writes = [
      env.BLUEBOX_TELEMETRY_KV.put(fpKey, JSON.stringify(fpRecord)),
      env.BLUEBOX_TELEMETRY_KV.put(eventKey, receipt(issueNumber, 1), { expirationTtl: EVENT_DEDUPE_TTL_SECONDS }),
    ];
    if (autoQuota) {
      writes.push(env.BLUEBOX_TELEMETRY_KV.put(autoQuota.key, String(autoQuota.count + 1), { expirationTtl: 90000 }));
    }
    await Promise.all(writes);
    console.log(JSON.stringify({ level: "info", event: "issue_created", kind: event.kind, source: sourceMode, issueNumber, fp: fpHash.slice(0, 10) }));
    return jsonResponse({ ok: true, status: "created", issueNumber, count: 1 }, 202);
  }

  const nextCount = (Number(existingFp.count) || 1) + 1;
  const versions = Array.isArray(existingFp.versions) ? [...existingFp.versions] : [];
  const isNewVersion = !versions.includes(event.appVersion);
  if (isNewVersion && versions.length < 32) {
    versions.push(event.appVersion);
  }
  const titles = Array.isArray(existingFp.titles) ? [...existingFp.titles] : [];
  const incomingTitle = typeof event.payload?.gameTitle === "string" && event.payload.gameTitle.trim().length > 0
    ? escapeMarkdownInline(event.payload.gameTitle)
    : null;
  const isNewTitle = Boolean(incomingTitle && !titles.includes(incomingTitle) && titles.length < 20);
  if (isNewTitle) {
    titles.push(incomingTitle);
  }
  const sources = Array.isArray(existingFp.sources) ? [...existingFp.sources] : [];
  const isNewSource = !sources.includes(sourceMode);
  if (isNewSource && sources.length < 8) {
    sources.push(sourceMode);
  }
  const hasUserNote = typeof event.userNote === "string" && event.userNote.trim().length > 0;
  let lastCommentedCount = Number(existingFp.lastCommentedCount) || 1;

  if (isProposal || shouldPostMilestoneComment(nextCount, isNewVersion) || isNewTitle || isNewSource || hasUserNote) {
    const commentLines = [
      `Telemetry aggregation update: **${nextCount}** total reports for fingerprint \`${fpHash.slice(0, 12)}\`.`,
      `- Latest source: \`${sourceMode}\` (${sourceMode === "manual" ? "用户提交" : "自动采集"}; seen sources: ${sources.map((s) => `\`${s}\``).join(", ")})`,
      `- Latest version: \`${event.appVersion}\` (seen versions: ${versions.map((v) => `\`${v}\``).join(", ")})`,
      ...(titles.length > 0 ? [`- Reported titles: ${titles.map((t) => `\`${t}\``).join(", ")}`] : []),
      `- Latest seen (UTC): \`${nowIso}\``,
    ];
    if (hasUserNote) {
      commentLines.push("", "**Additional User Note:**", "> " + event.userNote.trim().replace(/\r?\n/g, "\n> "));
    }
    const commentRes = await githubRequest(
      fetchImpl,
      env.GITHUB_TOKEN,
      `/repos/${repo}/issues/${existingFp.issueNumber}/comments`,
      { body: isProposal ? buildProposalBody(event) : commentLines.join("\n") }
    );
    if (commentRes.ok && (!isProposal || validNumber(commentRes.data?.id))) {
      lastCommentedCount = nextCount;
    } else if (commentRes.status === 404 || commentRes.status === 410) {
      console.log(JSON.stringify({ level: "warn", event: "issue_missing_recreating", oldIssueNumber: existingFp.issueNumber, status: commentRes.status }));
      const recreateRes = await githubRequest(fetchImpl, env.GITHUB_TOKEN, `/repos/${repo}/issues`, {
        title: buildIssueTitle(event),
        body: buildIssueBody(event),
        labels: buildLabels(event),
      });
      if (!recreateRes.ok || !validNumber(recreateRes.data?.number)) {
        console.log(JSON.stringify({ level: "error", event: "github_recreate_failed", status: recreateRes.status }));
        return jsonResponse({ ok: false, code: "upstream_error", message: "Failed to recreate telemetry issue upstream." }, 502);
      }
      const newIssueNumber = recreateRes.data.number;
      const recreatedFp = {
        issueNumber: newIssueNumber,
        count: 1,
        firstSeenUtc: event.createdUtc,
        lastSeenUtc: nowIso,
        versions: [event.appVersion],
        titles: incomingTitle ? [incomingTitle] : [],
        sources: [sourceMode],
        lastCommentedCount: 1,
      };
      await Promise.all([
        env.BLUEBOX_TELEMETRY_KV.put(fpKey, JSON.stringify(recreatedFp)),
        env.BLUEBOX_TELEMETRY_KV.put(eventKey, receipt(newIssueNumber, 1), {
          expirationTtl: EVENT_DEDUPE_TTL_SECONDS,
        }),
      ]);
      console.log(JSON.stringify({ level: "info", event: "issue_recreated", kind: event.kind, source: sourceMode, issueNumber: newIssueNumber, fp: fpHash.slice(0, 10) }));
      return jsonResponse({ ok: true, status: "created", issueNumber: newIssueNumber, count: 1 }, 202);
    } else {
      console.log(JSON.stringify({ level: "warn", event: "github_comment_failed", status: commentRes.status, issueNumber: existingFp.issueNumber }));
      if (isProposal) return jsonResponse({ ok: false, code: "upstream_error", message: "Failed to attach proposal evidence." }, 502);
    }
  }

  const updatedFp = {
    issueNumber: existingFp.issueNumber,
    count: nextCount,
    firstSeenUtc: existingFp.firstSeenUtc || event.createdUtc,
    lastSeenUtc: nowIso,
    versions,
    titles,
    sources,
    lastCommentedCount,
  };
  await Promise.all([
    env.BLUEBOX_TELEMETRY_KV.put(fpKey, JSON.stringify(updatedFp)),
    env.BLUEBOX_TELEMETRY_KV.put(eventKey, receipt(existingFp.issueNumber, nextCount), {
      expirationTtl: EVENT_DEDUPE_TTL_SECONDS,
    }),
  ]);
  console.log(JSON.stringify({ level: "info", event: "issue_aggregated", kind: event.kind, issueNumber: existingFp.issueNumber, count: nextCount }));
  return jsonResponse({ ok: true, status: "aggregated", issueNumber: existingFp.issueNumber, count: nextCount }, 202);
}

export default {
  async fetch(request, env, ctx) {
    try {
      return await handleRequest(request, env, ctx);
    } catch (error) {
      console.log(JSON.stringify({ level: "error", event: "unhandled_exception" }));
      return jsonResponse({ ok: false, code: "internal_error", message: "Internal relay error." }, 500);
    }
  },
};
