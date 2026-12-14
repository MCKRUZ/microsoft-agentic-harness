// review-findings.mjs: the findings state behind each PR's review summary comment (#987 step 2).
//
// The CI reviewers (correctness, security) each hand the Review Gate a findings artifact per run.
// The gate keeps one state per PR in which every finding has a stable name (F1, F2, ...) across
// pushes. Idea credited to Anthropic's pr-review-crew (`ci/state.py`, MIT), adapted:
//
//   * A finding stays open until a later completed review by the same reviewer lists it as
//     resolved, naming the line that resolves it, or a human dismisses it. Silence never closes one.
//   * `/dismiss F2 <wrong|intentional|didnt-matter> <reason>` dismisses one. It counts only from a
//     human with write access, in a comment never edited; an important finding needs an approver.
//     Dismissals are re-derived from the comments on every run, never stored in the state.
//   * Everything a reviewer writes is model output from the PR's own workflow copy: untrusted data.
//     It is validated, clipped and counted here; nothing in it is executed or trusted as markup.
//
// Pure functions only; the CLI and the rendering live in review-summary.mjs.

export const REVIEWERS = Object.freeze(['correctness', 'security']);
export const TAGS = Object.freeze(['important', 'nit', 'pre-existing']);
export const DISPOSITIONS = Object.freeze(['wrong', 'intentional', 'didnt-matter']);
// `no-artifact`: the run left no findings file (an older workflow copy, or it failed before packaging);
// the gate sets it from the API, never from an artifact.
export const STATUSES = Object.freeze(['not-required', 'completed', 'incomplete', 'no-verdict', 'no-artifact']);
const CONCLUSIONS = Object.freeze(['success', 'failure', 'cancelled', 'skipped', 'timed_out', 'action_required', 'neutral', 'stale', 'startup_failure']);
export const LIMITS = Object.freeze({
  findingsPerRun: 25, resolvedPerRun: 50, title: 200, reason: 300, path: 300, stateFindings: 120, stateRuns: 20,
});

const ANCHOR = /^(.+):([1-9]\d{0,6})$/;
const SAFE_PATH = /^[^\s:\u0000-\u001f][^:\u0000-\u001f]*$/;
const CLASS = /^[a-z0-9]+(?:-[a-z0-9]+){0,7}$/;
const FINDING_ID = /^F[1-9]\d{0,3}$/;
const DISMISS = /^\/dismiss[ \t]+(F[1-9]\d{0,3})[ \t]+(wrong|intentional|didnt-matter)[ \t]+(\S.*)$/i;
const VERDICT_LINE = { correctness: /^CORRECTNESS_VERDICT: (PASS|BLOCK)\b/, security: /^SECURITY_VERDICT: (PASS|BLOCK)\b/ };

const clip = (value, max) => String(value ?? '').replace(/\s+/g, ' ').trim().slice(0, max);
const isPath = (p) => typeof p === 'string' && p.length <= LIMITS.path && SAFE_PATH.test(p);
const isLine = (n) => Number.isInteger(n) && n >= 1 && n <= 9_999_999;
const asList = (value) => (Array.isArray(value) ? value : []);
const ATTEMPT = /^[1-9]\d{0,3}$/;
const ISO_TIME = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?Z$/;
const EMPTY_LISTS = Object.freeze({ findings: [], resolved: [], dropped: 0 });

export const emptyState = () => ({ v: 1, next: 1, runs: [], findings: [], dismissed: [] });

function normalizeFinding(raw) {
  const title = clip(raw?.title, LIMITS.title);
  if (!isPath(raw?.path) || !isLine(raw?.line) || !CLASS.test(String(raw?.class ?? ''))
    || !TAGS.includes(raw?.tag) || !title) return null;
  return { path: raw.path, line: raw.line, class: raw.class, tag: raw.tag, title };
}

function normalizeResolved(raw) {
  if (!FINDING_ID.test(String(raw?.id ?? '')) || !isPath(raw?.path) || !isLine(raw?.line)) return null;
  return { id: raw.id, path: raw.path, line: raw.line };
}

const isText = (v) => typeof v === 'string';
const isResolution = (r) => r === null || (isPath(r?.path) && isLine(r?.line) && isText(r?.head));

/**
 * A finding read back from a stored state passes the same checks as a reviewer's fresh output, plus
 * its bookkeeping. The state can be edited by hand, so it gets no more trust than model output.
 */
export function isStoredFinding(f) {
  const clean = normalizeFinding(f);
  return clean !== null && clean.title === f.title && FINDING_ID.test(String(f.id)) && REVIEWERS.includes(f.reviewer)
    && isText(f.firstHead) && isText(f.lastHead) && ISO_TIME.test(String(f.firstSeenAt)) && isResolution(f.resolved);
}

export function isStoredRun(r) {
  return REVIEWERS.includes(r?.reviewer) && STATUSES.includes(r.status) && isText(r.runId) && ATTEMPT.test(String(r.attempt))
    && isText(r.headSha) && (r.verdict === null || ['PASS', 'BLOCK'].includes(r.verdict))
    && Number.isInteger(r.dropped) && r.dropped >= 0 && (r.findingsError === null || isText(r.findingsError))
    && (r.conclusion === null || CONCLUSIONS.includes(r.conclusion));
}

/** The model writes `anchor: "path:line"`; the stored form splits it into path and line. */
function fromAnchor(raw) {
  const match = ANCHOR.exec(String(raw?.anchor ?? ''));
  return match ? { ...raw, path: match[1], line: Number(match[2]) } : null;
}

function cleanLists(findingList, resolvedList, toStored) {
  const findings = findingList.slice(0, LIMITS.findingsPerRun).map((f) => normalizeFinding(toStored(f))).filter(Boolean);
  const resolved = resolvedList.slice(0, LIMITS.resolvedPerRun).map((r) => normalizeResolved(toStored(r))).filter(Boolean);
  return { findings, resolved, dropped: findingList.length + resolvedList.length - findings.length - resolved.length };
}

/** A reviewer's own `{findings, resolved}` file (anchors) → stored-form entries, plus how many were dropped. */
export function cleanReviewerOutput(raw) {
  return cleanLists(asList(raw?.findings), asList(raw?.resolved), fromAnchor);
}

function parseJson(text) {
  if (text === null || text === undefined) return { value: null, error: 'missing' };
  try {
    return { value: JSON.parse(text), error: null };
  } catch {
    return { value: null, error: 'invalid-json' };
  }
}

/**
 * What a review run hands the gate. Built by the review workflow's shell, not by the model:
 * `required` says whether the reviewer had to run, `verdictText` is its verdict file (null if
 * absent), `findingsText` its findings file (null if absent). Only a completed run carries findings.
 */
export function packageArtifact({ reviewer, required, verdictText, findingsText, headSha, runId, attempt }) {
  if (!REVIEWERS.includes(reviewer)) throw new Error(`unknown reviewer ${reviewer}`);
  const [first = '', second = ''] = (verdictText ?? '').split(/\r?\n/);
  const verdict = VERDICT_LINE[reviewer].exec(first)?.[1] ?? null;
  const status = !required ? 'not-required'
    : verdict === null ? 'no-verdict'
      : /PROVISIONAL/.test(second) ? 'incomplete' : 'completed';
  const completed = status === 'completed';
  const parsed = completed ? parseJson(findingsText) : { value: null, error: null };
  const lists = completed ? cleanReviewerOutput(parsed.value) : EMPTY_LISTS;
  return {
    schema: 1, reviewer, headSha: String(headSha), runId: String(runId), attempt: String(attempt), status,
    verdict: completed ? verdict : null, findingsError: parsed.error, ...lists,
  };
}

/**
 * The facts about a review run that come from the GitHub API, never from its artifact: which
 * reviewer, head, run and attempt (a re-run keeps the run id).
 */
function runFacts({ reviewer, headSha, runId, attempt }) {
  if (!REVIEWERS.includes(reviewer) || !ATTEMPT.test(String(attempt))) throw new Error(`bad run facts for ${reviewer} run ${runId}`);
  return { reviewer, headSha: String(headSha), runId: String(runId), attempt: String(attempt) };
}

/**
 * Re-checks an artifact downloaded from a review run against what the GitHub API says about that
 * run. The artifact was written by the PR's own workflow copy, so its fields prove nothing alone.
 */
export function validateArtifact(raw, expected) {
  if (raw?.schema !== 1) throw new Error('artifact schema is not 1');
  const facts = runFacts(expected);
  const same = raw.reviewer === facts.reviewer && String(raw.headSha) === facts.headSha
    && String(raw.runId) === facts.runId && String(raw.attempt) === facts.attempt;
  if (!same) throw new Error(`artifact does not match run ${facts.runId} attempt ${facts.attempt} (${facts.reviewer} at ${facts.headSha})`);
  const status = STATUSES.includes(raw.status) && raw.status !== 'no-artifact' ? raw.status : 'no-verdict';
  const completed = status === 'completed';
  const verdict = completed && ['PASS', 'BLOCK'].includes(raw.verdict) ? raw.verdict : null;
  const lists = completed ? cleanLists(asList(raw.findings), asList(raw.resolved), (x) => x) : EMPTY_LISTS;
  const priorDrops = Number.isInteger(raw.dropped) && raw.dropped > 0 ? raw.dropped : 0;
  return {
    ...facts, status, verdict, findingsError: clip(raw.findingsError, 40) || null, ...lists, dropped: lists.dropped + priorDrops,
  };
}

/** A run the API reports but that left no artifact: shown with its check conclusion, carrying no findings. */
export function missingArtifactRun(entry) {
  return {
    ...runFacts(entry), status: 'no-artifact', verdict: null, findingsError: null,
    conclusion: CONCLUSIONS.includes(entry.conclusion) ? entry.conclusion : null, ...EMPTY_LISTS,
  };
}

const isOpen = (f) => !f.resolved;
const strongerTag = (a, b) => (a === 'important' || b === 'important' ? 'important' : b);

function applyResolutions(findings, run) {
  return findings.map((f) => {
    const resolution = run.resolved.find((r) => r.id === f.id);
    if (!resolution || f.reviewer !== run.reviewer || !isOpen(f)) return f;
    return { ...f, resolved: { head: run.headSha, path: resolution.path, line: resolution.line } };
  });
}

function matchFindings(findings, next, run, dismissed, seenAt) {
  // A reported finding takes the first unclaimed open finding with the same reviewer, path and class
  // (its line moves between pushes); anything left over is new and gets the next free name. A
  // dismissed finding claims nothing: a new defect of the same kind must never arrive pre-dismissed.
  return run.findings.reduce((acc, reported) => {
    const match = acc.findings.find((f) => isOpen(f) && !dismissed.includes(f.id) && !acc.claimed.includes(f.id)
      && f.reviewer === run.reviewer && f.path === reported.path && f.class === reported.class);
    if (match) {
      const updated = { ...match, line: reported.line, title: reported.title, tag: strongerTag(match.tag, reported.tag), lastHead: run.headSha };
      return { ...acc, claimed: [...acc.claimed, match.id], findings: acc.findings.map((f) => (f.id === match.id ? updated : f)) };
    }
    const created = {
      id: `F${acc.next}`, reviewer: run.reviewer, ...reported, firstHead: run.headSha, lastHead: run.headSha, firstSeenAt: seenAt, resolved: null,
    };
    return { ...acc, next: acc.next + 1, findings: [...acc.findings, created] };
  }, { findings, next, claimed: [] });
}

function capFindings(findings) {
  // Open findings are never dropped (silence never closes one); the oldest resolved ones go first.
  const room = Math.max(0, LIMITS.stateFindings - findings.filter(isOpen).length);
  const resolved = findings.filter((f) => !isOpen(f));
  const kept = new Set(room === 0 ? [] : resolved.slice(-room).map((f) => f.id));
  return findings.filter((f) => isOpen(f) || kept.has(f.id));
}

/**
 * Folds one validated run into the state. Resolutions apply before matching, so a run that fixes
 * F2 and reports a new finding of the same kind opens F<next> rather than reviving F2. `dismissed`
 * lists the IDs humans have validly dismissed. `seenAt` is when the gate gives a new finding its
 * name: nobody can name it before then, so an older /dismiss never counts for it, even when names
 * restart after a lost state. Merging the same run attempt twice changes nothing; a re-run is a
 * new attempt and is merged.
 */
export function mergeRun(state, run, { dismissed = [], seenAt }) {
  if (!ISO_TIME.test(String(seenAt))) throw new Error('mergeRun needs the time the names are given');
  if (state.runs.some((r) => r.reviewer === run.reviewer && r.runId === run.runId && r.attempt === run.attempt)) return state;
  const matched = matchFindings(applyResolutions(state.findings, run), state.next, run, dismissed, seenAt);
  const runEntry = {
    reviewer: run.reviewer, runId: run.runId, attempt: run.attempt, headSha: run.headSha, status: run.status,
    verdict: run.verdict, dropped: run.dropped, findingsError: run.findingsError, conclusion: run.conclusion ?? null,
  };
  return {
    v: 1, next: matched.next, runs: [runEntry, ...state.runs].slice(0, LIMITS.stateRuns),
    findings: capFindings(matched.findings), dismissed: state.dismissed ?? [],
  };
}

/** `/dismiss F2 wrong <reason>` on a comment's first line → { id, disposition, reason }, or null. */
export function parseDismiss(body) {
  const first = String(body ?? '').split(/\r?\n/, 1)[0].trim();
  const match = DISMISS.exec(first);
  if (!match) return null;
  return { id: match[1].toUpperCase(), disposition: match[2].toLowerCase(), reason: clip(match[3], LIMITS.reason) };
}

function dismissalProblem(comment, finding, policy) {
  const login = String(comment.login ?? '').toLowerCase();
  if (comment.isBot || login.endsWith('[bot]')) return 'a bot cannot dismiss a finding';
  if (comment.createdAt !== comment.updatedAt) return 'the comment was edited; post a new one';
  if ((policy.unchecked ?? []).includes(login)) return 'its write access could not be checked; post it again later';
  if (!policy.writers.includes(login)) return 'needs write access to the repository';
  if (!finding) return 'no such finding';
  // A name can be given again if the state is lost; a dismissal older than the finding meant another one.
  if (!(Date.parse(comment.createdAt) > Date.parse(finding.firstSeenAt))) return 'posted before this finding was reported';
  if (!isOpen(finding)) return 'already resolved';
  if (finding.tag === 'important' && !policy.approvers.includes(login)) return 'an important finding needs an approver';
  return null;
}

/**
 * Comments (oldest first: {id, login, isBot, createdAt, updatedAt, body}) → the dismissals that
 * count, keyed by finding ID (the last valid one wins), and the ones refused with why.
 * `policy.writers` and `policy.approvers` are lowercased logins the caller resolved; `policy.unchecked`
 * lists those whose access lookup failed, so the refusal says why.
 */
export function applyDismissals(state, comments, policy) {
  return comments.reduce((acc, comment) => {
    const request = parseDismiss(comment.body);
    if (!request) return acc;
    const finding = state.findings.find((f) => f.id === request.id);
    const problem = dismissalProblem(comment, finding, policy);
    const login = String(comment.login ?? '');
    if (problem) return { ...acc, rejected: [...acc.rejected, { commentId: comment.id, login, id: request.id, problem }] };
    const dismissal = { by: login, commentId: comment.id, disposition: request.disposition, reason: request.reason };
    return { ...acc, dismissed: { ...acc.dismissed, [request.id]: dismissal } };
  }, { dismissed: {}, rejected: [] });
}
