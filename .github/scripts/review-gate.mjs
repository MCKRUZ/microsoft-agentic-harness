// review-gate.mjs: the Review Gate's decision and its memory (#987 step 3; the pass rule and the
// reasons for this store are in documentation/design/987-review-gate-proposal.md, "How the gate
// decides").
//
// One run judges one PR at its current head:
//   1. it reads its memory (the tier floor and the named findings) back from the Gate App's own
//      check runs, which only that App can create or edit and nobody can delete;
//   2. it computes the tier from GitHub's list of changed files, held at that floor;
//   3. it folds the review runs and /dismiss comments into the findings (review-summary.mjs);
//   4. on tier 2, it checks the /signoff comments against the change's fingerprint (signoff.mjs);
//   5. it applies the pass rule and writes the check run that the workflow posts as the Gate App.
// Every input is a file the workflow fetched from GitHub's API. Nothing here reads PR code.
//
// CLI:
//   node review-gate.mjs evaluate --mode observe|enforce --app-id <id> --pr <n> --head <sha>
//        --prior-runs runs.json --memory-complete true|false --files files.json --changed-files <n> --comments comments.json
//        --manifest manifest.json --permissions perms.json --approvers "a,b" --signoff-approvers "a,b"
//        --fingerprint fingerprint.json --breakers issues.json --out-dir <dir>
//   Writes <dir>/body.md (the summary comment) and <dir>/check.json (the check run to POST), and
//   appends tier=<n> and comment_id=<id> to $GITHUB_OUTPUT. A missing --files, --changed-files,
//   --fingerprint or --breakers file means that lookup failed, and the gate fails closed for it. --memory-complete
//   false means GitHub listed fewer of the PR's commits or force pushes than it has, so earlier runs
//   may be missing and the tier is held at 2.
import { appendFileSync, existsSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { deflateRawSync, inflateRawSync } from 'node:zlib';
import { fileURLToPath } from 'node:url';
import { classify, normalizeFiles } from './tier-rules.mjs';
import { REVIEWERS, emptyState } from './review-findings.mjs';
import { escapeText, isSummaryState, normalizeComments, parseArgs, readJson, reviewSelfEdits, update } from './review-summary.mjs';
import { checkSignoff, readFingerprint, readSeen, recordSeen } from './signoff.mjs';

export const CHECK_NAME = 'review-gate';
export const MODES = Object.freeze(['observe', 'enforce']);
export const BREAKER_LABEL = 'rails:breaker';
const STATE = /<!-- rail:review-gate-state:([A-Za-z0-9+/=]+) -->/;
const MAX_OUTPUT = 65_000; // GitHub caps a check run's output summary and text at 65,535 characters each

// `seen` (added in step 4, so a step-3 state has none) lists the heads whose fingerprint the gate showed.
export const emptyGateState = (pr) => ({ v: 1, pr, floor: 0, summary: emptyState(), seen: [] });
export const externalId = (pr) => `pr-${pr}`;

export function encodeGateState(state) {
  const line = `<!-- rail:review-gate-state:${deflateRawSync(Buffer.from(JSON.stringify(state))).toString('base64')} -->`;
  if (line.length > MAX_OUTPUT) throw new Error('the gate state does not fit in a check run');
  return line;
}

/** The state in one check run's output text, or null when there is none or it is malformed. */
export function parseGateState(text) {
  const match = STATE.exec(String(text ?? ''));
  if (!match) return null;
  try {
    const state = JSON.parse(inflateRawSync(Buffer.from(match[1], 'base64')).toString('utf8'));
    const seen = readSeen(state?.seen);
    return state?.v === 1 && Number.isInteger(state.pr) && [0, 1, 2].includes(state.floor) && isSummaryState(state.summary) && seen
      ? { ...state, seen } : null;
  } catch {
    return null;
  }
}

/**
 * The Gate App's earlier check runs for THIS PR (any nesting the workflow collected) → the state to
 * start from: the newest run's findings and the highest floor any run holds. A commit can belong to
 * several PRs, so a run counts only if both its external_id and its state name this PR; a run by
 * another app or under another name is ignored whatever it says. One of our own runs that cannot be
 * read is a bug in the gate, so the run stops rather than forget findings. When the workflow could
 * not list every commit the PR has had (`complete` false), this run is held at tier 2 (`hold`), but
 * the floor it remembers stays the true maximum, so a one-off short list does not stick.
 */
export function priorState(runs, appId, pr, { complete = true } = {}) {
  const mine = [runs].flat(Infinity).filter((r) => r?.app?.id === appId && r.name === CHECK_NAME && Number.isInteger(r.id)
    && r.external_id === externalId(pr));
  const read = mine.map((r) => ({ id: r.id, state: parseGateState(r.output?.text) }));
  const bad = read.filter((r) => !r.state);
  if (bad.length) {
    throw new Error(`the gate cannot read its own earlier check run${bad.length > 1 ? 's' : ''} ${bad.map((r) => r.id).join(', ')}; `
      + 'this is a gate bug: fix the reader on main and comment /gate (RAILS.md, "Review gate check")');
  }
  const ours = read.filter((r) => r.state.pr === pr).sort((a, b) => a.id - b.id);
  const base = ours.length ? { ...ours.at(-1).state, floor: Math.max(...ours.map((r) => r.state.floor)) } : emptyGateState(pr);
  if (complete) return { state: base, hold: 0, warning: null };
  return {
    state: base, hold: 2,
    warning: 'GitHub listed fewer of this PR\'s commits or force pushes than it has, so earlier gate runs may be missing and the tier is held at 2.',
  };
}

/** GitHub's issue list (pages or flat), or null when the lookup failed → the open breakers. */
export function openBreakers(issues) {
  if (issues === null) return { open: true, numbers: [], unknown: true };
  const numbers = [issues].flat(2).filter((i) => i && !i.pull_request && i.state === 'open'
    && (i.labels ?? []).some((l) => (l?.name ?? l) === BREAKER_LABEL) && Number.isInteger(i.number)).map((i) => i.number);
  return { open: numbers.length > 0, numbers, unknown: false };
}

const openImportant = (summary) => summary.findings
  .filter((f) => !f.resolved && f.tag === 'important' && !summary.dismissed.includes(f.id)).map((f) => f.id);

function outcome(waiting, important, signed, effectiveTier) {
  if (waiting.length) return ['failure', `Waiting for the ${waiting.join(' and ')} review to finish`];
  if (important.length) return ['failure', `Open important finding${important.length > 1 ? 's' : ''}: ${important.join(', ')}`];
  if (!signed) return ['failure', 'Tier 2 needs a sign-off'];
  return ['success', `Tier ${effectiveTier}: both reviews finished and no important finding is open`];
}

/**
 * The pass rule. `manifest` lists the completed review runs for this head; `signoff` is
 * checkSignoff's result, and a tier-2 PR passes only with a valid one. While a breaker is open, tier 0
 * counts as 1.
 */
export const effectiveTierOf = (tier, breakers) => (tier === 0 && breakers.open ? 1 : tier);

export function decide({ tier, breakers, manifest, summary, signoff = null }) {
  const effectiveTier = effectiveTierOf(tier, breakers);
  const waiting = REVIEWERS.filter((r) => !manifest.some((e) => e.reviewer === r));
  const important = openImportant(summary);
  const [result, title] = outcome(waiting, important, effectiveTier < 2 || signoff?.valid === true, effectiveTier);
  return { result, title, effectiveTier, waiting, important, agentMayMerge: result === 'success' && effectiveTier === 0 };
}

function breakerNote(tier, decision, breakers) {
  if (decision.effectiveTier === tier) return '';
  const which = breakers.unknown ? 'the breaker lookup failed, so one is assumed open' : `breaker ${breakers.numbers.map((n) => `#${n}`).join(', ')} is open`;
  return ` (counts as tier ${decision.effectiveTier}: ${which})`;
}

/** The check run to POST. Observe mode is always neutral; enforce mode is only success or failure. */
export function checkRun({ mode, head, tier, reasons, breakers, decision, state, signoff = { line: 'not needed', refused: [] }, warnings = [] }) {
  if (!MODES.includes(mode)) throw new Error(`unknown mode ${mode}`);
  const conclusion = mode === 'enforce' ? decision.result : 'neutral';
  const title = mode === 'enforce' ? decision.title : `Observe mode, would ${decision.result === 'success' ? 'pass' : 'fail'}: ${decision.title}`;
  const summary = [
    `**Tier ${tier}**${breakerNote(tier, decision, breakers)}: ${escapeText(reasons.join('; '))}`,
    `**Reviews at this head:** ${REVIEWERS.map((r) => `${r} ${decision.waiting.includes(r) ? 'not finished' : 'finished'}`).join(', ')}`,
    `**Open important findings:** ${decision.important.join(', ') || 'none'}`,
    `**Sign-off:** ${signoff.line}`,
    ...signoff.refused.map((r) => `> ${r}`),
    `**The agent may merge this on its own:** ${decision.agentMayMerge ? 'yes' : 'no'}`,
    ...warnings.map((w) => `> ${escapeText(w)}`),
    ...(mode === 'observe' ? ['_Observe mode: this check is always neutral and blocks nothing._'] : []),
  ].join('\n\n').slice(0, MAX_OUTPUT);
  return {
    name: CHECK_NAME, head_sha: head, external_id: externalId(state.pr), status: 'completed', conclusion,
    output: { title: title.slice(0, 200), summary, text: encodeGateState(state) },
  };
}

/** The tier, held at the floor. A failed lookup is tier 2 for this run but never raises the floor. */
function tierOf(files, changedFiles, floor, hold) {
  if (!files || changedFiles === null) return { tier: 2, reasons: ['could not list the changed files (failing closed)'], failed: true };
  try {
    const normalized = normalizeFiles(files);
    const remembered = classify(normalized, { truncated: normalized.length < changedFiles, floor });
    if (hold <= remembered.tier) return { ...remembered, stored: remembered.tier, failed: false };
    return { tier: hold, reasons: [...remembered.reasons, `held at tier ${hold} for this run: earlier gate runs may be missing`], stored: remembered.tier, failed: false };
  } catch {
    return { tier: 2, reasons: ['could not classify the change (failing closed)'], failed: true };
  }
}

const MAX_REFUSED_SIGNOFFS = 3;

/** The sign-off line (Markdown the gate wrote: the fingerprint in a code span) and its refusals. */
function signoffNotes(effectiveTier, signoff, current) {
  if (effectiveTier < 2) return { line: 'not needed', refused: [] };
  const line = signoff.valid ? `given by ${escapeText(signoff.by)} for fingerprint \`${signoff.fingerprint}\``
    : !current ? 'needed, but the gate could not fingerprint this head; comment `/gate` to retry'
      : !current.fingerprint ? 'needed, but this PR changes nothing to sign'
        : `needed: an approver comments \`/signoff ${current.fingerprint}\``;
  const refused = signoff.rejected.slice(0, MAX_REFUSED_SIGNOFFS)
    .map((r) => `\`/signoff\` by ${escapeText(r.login)} was not counted: ${escapeText(r.problem)}.`);
  return { line, refused };
}

export function evaluate({
  mode, appId, pr, head, priorRuns, memoryComplete = true, files, changedFiles, comments, manifest, permissions, approvers,
  signoffApprovers = approvers, fingerprint = null, breakers, now = new Date().toISOString(),
}) {
  const prior = priorState(priorRuns, appId, pr, { complete: memoryComplete });
  const tiered = tierOf(files, changedFiles, prior.state.floor, prior.hold);
  const warnings = prior.warning ? [prior.warning] : [];
  const effectiveTier = effectiveTierOf(tiered.tier, breakers);
  const current = readFingerprint(fingerprint, head);
  // A head counts as shown only when the check asked for a sign-off on it, i.e. at tier 2.
  const seen = effectiveTier < 2 ? prior.state.seen : recordSeen(prior.state.seen, current, now);
  const holders = (level) => Object.entries(permissions).filter(([, p]) => p === level).map(([l]) => l);
  const signoff = checkSignoff({ comments, approvers: signoffApprovers, writers: holders('write'), unchecked: holders('error'), seen, current });
  const notes = signoffNotes(effectiveTier, signoff, current);
  const gateNotes = effectiveTier < 2 ? [] : [`**Sign-off:** ${notes.line}`, ...notes.refused];
  const summary = update({
    comments, prior: prior.state.summary, manifest, permissions, approvers, untrusted: reviewSelfEdits(files ?? []), head, warnings, gateNotes, now,
  });
  const decision = decide({ tier: tiered.tier, breakers, manifest, summary: summary.state, signoff });
  const state = { v: 1, pr, floor: tiered.failed ? prior.state.floor : tiered.stored, summary: summary.state, seen };
  return {
    tier: tiered.tier, body: summary.body, commentId: summary.commentId,
    check: checkRun({ mode, head, tier: tiered.tier, reasons: tiered.reasons, breakers, decision, state, signoff: notes, warnings }),
  };
}

const optionalJson = (file) => (file && existsSync(file) ? readJson(file) : null);
const logins = (list) => String(list ?? '').split(',').map((s) => s.trim()).filter(Boolean);

function main(argv) {
  const [command, ...rest] = argv;
  if (command !== 'evaluate') throw new Error(`unknown command ${command}`);
  const a = parseArgs(rest);
  const appId = Number(a['app-id']);
  if (!Number.isInteger(appId) || appId <= 0) throw new Error('--app-id must be the Gate App id');
  const pr = Number(a.pr);
  if (!Number.isInteger(pr) || pr <= 0) throw new Error('--pr must be the PR number');
  if (!['true', 'false'].includes(a['memory-complete'])) throw new Error('--memory-complete must be true or false');
  if (!/^[0-9a-f]{40}$/.test(a.head ?? '')) throw new Error('--head must be a full commit SHA');
  if (!a['out-dir']) throw new Error('--out-dir is required');
  const result = evaluate({
    mode: a.mode, appId, pr, head: a.head, priorRuns: readJson(a['prior-runs']), memoryComplete: a['memory-complete'] === 'true', files: optionalJson(a.files),
    changedFiles: /^\d+$/.test(a['changed-files'] ?? '') ? Number(a['changed-files']) : null,
    comments: normalizeComments(readJson(a.comments)), manifest: readJson(a.manifest), permissions: readJson(a.permissions),
    approvers: logins(a.approvers), signoffApprovers: logins(a['signoff-approvers']), fingerprint: optionalJson(a.fingerprint),
    breakers: openBreakers(optionalJson(a.breakers)),
  });
  writeFileSync(join(a['out-dir'], 'body.md'), result.body);
  writeFileSync(join(a['out-dir'], 'check.json'), JSON.stringify(result.check));
  if (process.env.GITHUB_OUTPUT) appendFileSync(process.env.GITHUB_OUTPUT, `tier=${result.tier}\ncomment_id=${result.commentId ?? ''}\n`);
}

if (process.argv[1] && fileURLToPath(import.meta.url) === process.argv[1]) {
  try {
    main(process.argv.slice(2));
  } catch (error) {
    process.stderr.write(`review-gate: ${error.message}\n`);
    process.exit(2);
  }
}
