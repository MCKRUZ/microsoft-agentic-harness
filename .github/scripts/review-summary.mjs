// review-summary.mjs: renders and updates each PR's single review summary comment (#987 step 2).
//
// The findings logic lives in review-findings.mjs; this file turns it into the comment and is the
// CLI the workflows call. The comment carries its own state (compressed, in a hidden marker) so a
// finding keeps its name across pushes.
//
// KNOWN LIMIT, carried into step 3 on purpose: the state is not tamper-proof. Anyone with write
// access can edit the comment, and so can the PR's OWN review run: it holds a github-actions[bot]
// token with pull-requests:write, the same identity that posts this summary, so a PR can post or
// rewrite a summary and its state. The state is therefore re-validated as strictly as model output
// on every read, and nothing gates on it in observe mode. Step 3 moves it into the Gate App's
// check run, which only the Gate App can write.
//
// CLI (all inputs are files; output goes to --out and, for update, to $GITHUB_OUTPUT):
//   node review-summary.mjs package --reviewer correctness --required true --verdict-file v.txt
//        --findings-file f.json --head <sha> --run-id <id> --attempt <n> --out artifact.json
//   node review-summary.mjs open-findings --comments comments.json --reviewer correctness --out open.json
//   node review-summary.mjs update --comments comments.json --manifest runs.json --permissions perms.json
//        --approvers "a,b" --files pr-files.json --head <sha> --out body.md
import { appendFileSync, existsSync, readFileSync, statSync, writeFileSync } from 'node:fs';
import { deflateRawSync, inflateRawSync } from 'node:zlib';
import { fileURLToPath } from 'node:url';
import {
  REVIEWERS, isStoredFinding, isStoredRun, emptyState, packageArtifact, validateArtifact, missingArtifactRun, mergeRun, applyDismissals,
} from './review-findings.mjs';

export const MARKER = '<!-- rail:review-summary -->';
export const SUMMARY_AUTHOR = 'github-actions[bot]';
const STATE = /<!-- rail:review-summary-state:([A-Za-z0-9+/=]+) -->/;
const MAX_BODY = 65_000;
const MAX_REFUSED = 20;

// The files that decide what a reviewer sees and how its result is read. A PR that edits one ran
// its own version of the review, so the summary says so above the findings.
export const REVIEW_FILES = Object.freeze([
  '.github/workflows/correctness-review.yml', '.github/workflows/security-review.yml',
  '.github/correctness-review-rubric.md', '.github/security-review-rubric.md',
  '.github/scripts/review-summary.mjs', '.github/scripts/review-findings.mjs',
  '.github/scripts/security-gate-scope.sh', '.github/scripts/override-applied-by-owner.sh', 'scripts/rails/diff-anchors.sh',
]);

/** GitHub's `pulls/{n}/files` records (pages or flat) → the review files the PR touches, renames included. */
export function reviewSelfEdits(files) {
  const touched = [files].flat(2).filter(Boolean).flatMap((f) => [f.filename, f.previous_filename]).filter(Boolean);
  return REVIEW_FILES.filter((path) => touched.includes(path));
}

/** Untrusted text → safe inside a Markdown table cell: no HTML, no links, no pipes, no @mentions. */
export function escapeText(value) {
  return String(value ?? '')
    .replace(/[\r\n]+/g, ' ')
    // No autolinks: break URLs and #123 / owner/repo#123 references with a zero-width space. This
    // runs first, so the &#NN; entities written below are not broken by it.
    .replace(/:\/\//g, ':\u200b//').replace(/www\./gi, (w) => `${w.slice(0, 3)}\u200b.`).replace(/#(?=\d)/g, '#\u200b')
    .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
    .replace(/\|/g, '&#124;').replace(/`/g, '&#96;').replace(/\[/g, '&#91;').replace(/\]/g, '&#93;')
    .replace(/\\/g, '&#92;').replace(/@/g, '@\u200b');
}

export const encodeState = (state) => deflateRawSync(Buffer.from(JSON.stringify(state))).toString('base64');

/** The state hidden in a summary comment, or an empty state plus a warning when it cannot be read. */
export function parseState(body) {
  const match = STATE.exec(String(body ?? ''));
  if (!match) return { state: emptyState(), warning: null };
  try {
    const state = JSON.parse(inflateRawSync(Buffer.from(match[1], 'base64')).toString('utf8'));
    const ok = state?.v === 1 && Number.isInteger(state.next) && Array.isArray(state.runs)
      && state.runs.every(isStoredRun) && Array.isArray(state.findings) && state.findings.every(isStoredFinding)
      && state.findings.every((f) => Number(f.id.slice(1)) < state.next)
      && Array.isArray(state.dismissed) && state.dismissed.every((id) => state.findings.some((f) => f.id === id));
    if (ok) return { state, warning: null };
  } catch { /* falls through to the warning below */ }
  return { state: emptyState(), warning: 'The previous summary state could not be read, so finding names restarted.' };
}

/** GitHub's issue-comment records (paginated pages or a flat list) → the fields this module reads. */
export function normalizeComments(raw) {
  return [raw].flat(2).filter(Boolean).map((c) => ({
    id: c.id, login: c.user?.login ?? '', isBot: c.user?.type === 'Bot',
    createdAt: c.created_at, updatedAt: c.updated_at, body: c.body ?? '',
  }));
}

/** The newest summary comment the workflow itself posted; others that copy the marker are ignored. */
export const findSummary = (comments) => comments.filter((c) => c.login === SUMMARY_AUTHOR && c.body.startsWith(MARKER)).at(-1) ?? null;

const shortSha = (sha) => escapeText(String(sha ?? '').slice(0, 7));
// Inside a code span entities render literally, so the path is made safe differently: no backticks,
// pipes escaped (GFM honours `\|` in a table cell even inside code). HTML and @ are inert in code.
const where = (p) => `\`${p.path.replace(/`/g, '').replace(/\|/g, '\\|')}:${p.line}\``;
const tagLabel = (tag) => (tag === 'important' ? '**important**' : tag);

function reviewerLine(state, head) {
  return REVIEWERS.map((reviewer) => {
    const run = state.runs.find((r) => r.reviewer === reviewer);
    if (!run) return `${reviewer}: no run yet`;
    const status = run.status === 'completed' ? `**${run.verdict}**`
      : run.status === 'no-artifact' ? `no findings file (check ${escapeText(run.conclusion ?? 'unknown')})`
        : run.status.replace('-', ' ');
    const stale = run.headSha === head ? '' : ` (on older head \`${shortSha(run.headSha)}\`)`;
    return `${reviewer}: ${status}${stale}`;
  }).join(' · ');
}

const FINDINGS_ERRORS = {
  missing: 'findings file was missing', 'invalid-json': 'findings file was not valid JSON',
  'too-large': 'artifact was too large to read', 'invalid-artifact': 'artifact was not valid JSON',
  refused: 'artifact did not match the run it came from',
};

function runWarnings(state, head) {
  return state.runs.filter((r) => r.headSha === head && (r.dropped > 0 || r.findingsError)).map((r) => (r.findingsError
    ? `- The ${r.reviewer} review's ${FINDINGS_ERRORS[r.findingsError] ?? 'findings could not be read'}; its findings are not listed.`
    : `- ${r.dropped} malformed ${r.reviewer} finding(s) were dropped.`));
}

function table(header, rows, limit) {
  if (rows.length === 0) return [];
  const shown = rows.slice(0, limit);
  const more = rows.length > shown.length ? [`\n…and ${rows.length - shown.length} more.`] : [];
  return [header, `|${'---|'.repeat(header.split('|').length - 2)}`, ...shown, ...more];
}

function sections(state, dismissed, head, rowLimit) {
  const open = state.findings.filter((f) => !f.resolved && !dismissed[f.id]);
  const gone = state.findings.filter((f) => !f.resolved && dismissed[f.id]);
  const fixed = state.findings.filter((f) => f.resolved);
  const important = open.filter((f) => f.tag === 'important').length;
  const counts = `**${open.length} open** (${important} important) · ${gone.length} dismissed · ${fixed.length} resolved`;
  const openRows = open.map((f) => `| **${f.id}** | ${tagLabel(f.tag)} | ${escapeText(f.title)} | ${where(f)} | ${f.reviewer} |`);
  const goneRows = gone.map((f) => {
    const d = dismissed[f.id];
    return `| ${f.id} | ${escapeText(f.title)} | ${d.disposition}: ${escapeText(d.reason)} | ${escapeText(d.by)} |`;
  });
  const fixedRows = fixed.map((f) => `| ${f.id} | ${escapeText(f.title)} | ${where(f.resolved)} at \`${shortSha(f.resolved.head)}\` |`);
  const fold = (title, rows) => (rows.length ? [`<details><summary>${title}</summary>`, '', ...rows, '', '</details>'] : []);
  return {
    head: [`Head \`${shortSha(head)}\` · ${reviewerLine(state, head)}`, '', counts],
    open: table('| ID | Tag | Finding | Where | Reviewer |', openRows, rowLimit),
    dismissed: fold(`Dismissed (${gone.length})`, table('| ID | Finding | Decision | By |', goneRows, rowLimit)),
    resolved: fold(`Resolved (${fixed.length})`, table('| ID | Finding | Fixed at |', fixedRows, rowLimit)),
  };
}

const HOW_TO = 'To dismiss a finding, post a new comment whose first line is `/dismiss F2 wrong|intentional|didnt-matter <reason>`. '
  + 'It needs write access, an important finding needs an approver (`RAILS_OVERRIDE_APPROVERS`), and an edited comment does not count. '
  + 'A finding closes when a later review names the line that fixes it; a review that just stops mentioning it does not close it.';

/** The whole comment body: marker, findings, refusals, how-to, state. Shrinks its tables to fit. */
export function render({ state, dismissals, head, untrusted = [], warnings = [] }) {
  const banner = untrusted.length
    ? [`> **This PR changes the review itself** (${untrusted.map(escapeText).join(', ')}). The findings below come from the PR's own copy of the reviewers.`, '']
    : [];
  const refusedAll = dismissals.rejected.map((r) => `- \`/dismiss ${r.id}\` by ${escapeText(r.login)} was not counted: ${r.problem}.`);
  const refused = refusedAll.length > MAX_REFUSED
    ? [...refusedAll.slice(-MAX_REFUSED), `- …and ${refusedAll.length - MAX_REFUSED} earlier /dismiss comment(s) not counted.`]
    : refusedAll;
  const notes = [...warnings.map((w) => `- ${escapeText(w)}`), ...runWarnings(state, head), ...refused];
  const stateLine = `<!-- rail:review-summary-state:${encodeState(state)} -->`;
  const build = (rowLimit, keepFolds) => {
    const s = sections(state, dismissals.dismissed, head, rowLimit);
    return [MARKER, '### Review summary', '', ...banner, ...s.head, '', ...s.open, '',
      ...(keepFolds ? [...s.dismissed, '', ...s.resolved, ''] : []), ...notes, ...(notes.length ? [''] : []),
      `<sub>${HOW_TO}</sub>`, '', stateLine].join('\n');
  };
  const attempts = [[Infinity, true], [Infinity, false], [40, false], [10, false]];
  const body = attempts.map(([limit, folds]) => build(limit, folds)).find((b) => b.length <= MAX_BODY);
  if (!body) throw new Error(`review summary does not fit in a comment (state holds ${state.findings.length} findings)`);
  return body;
}

/** The open findings of one reviewer, in the anchor form its prompt reads and its output uses. */
export function openFindings(state, reviewer) {
  const mine = state.findings.filter((f) => f.reviewer === reviewer && !f.resolved);
  const shape = (f) => ({ id: f.id, anchor: `${f.path}:${f.line}`, class: f.class, tag: f.tag, title: f.title });
  return {
    open: mine.filter((f) => !state.dismissed.includes(f.id)).map(shape),
    dismissed: mine.filter((f) => state.dismissed.includes(f.id)).map(shape),
  };
}

const MAX_ARTIFACT_BYTES = 1_000_000;

function loadRun(entry) {
  if (!entry.artifactFile || !existsSync(entry.artifactFile)) return missingArtifactRun(entry);
  const refused = (why) => ({ ...missingArtifactRun(entry), status: 'no-verdict', conclusion: null, findingsError: why });
  if (statSync(entry.artifactFile).size > MAX_ARTIFACT_BYTES) return refused('too-large');
  const parsed = (() => {
    try {
      return JSON.parse(readFileSync(entry.artifactFile, 'utf8'));
    } catch {
      return undefined;
    }
  })();
  if (parsed === undefined) return refused('invalid-artifact');
  try {
    return validateArtifact(parsed, entry);
  } catch {
    return refused('refused');
  }
}

/**
 * Folds the runs in the manifest into the previous state and renders the new body. Dismissals are
 * worked out twice: against the prior state, so a dismissed finding claims no new report, and
 * against the new state, for the comment. `permissions` maps login → "write" | "read" | "error".
 */
export function update({ comments, manifest, permissions, approvers, untrusted, head, now = new Date().toISOString() }) {
  const previous = findSummary(comments);
  const { state: prior, warning } = parseState(previous?.body);
  const logins = (level) => Object.entries(permissions).filter(([, p]) => p === level).map(([l]) => l.toLowerCase());
  const policy = { writers: logins('write'), unchecked: logins('error'), approvers: approvers.map((a) => a.toLowerCase()) };
  const closed = Object.keys(applyDismissals(prior, comments, policy).dismissed);
  const merged = manifest.filter((e) => REVIEWERS.includes(e.reviewer)).map(loadRun).reduce((st, run) => mergeRun(st, run, { dismissed: closed, seenAt: now }), prior);
  const dismissals = applyDismissals(merged, comments, policy);
  const state = { ...merged, dismissed: Object.keys(dismissals.dismissed) };
  const body = render({ state, dismissals, head, untrusted, warnings: warning ? [warning] : [] });
  return { body, commentId: previous?.id ?? null };
}

const readJson = (file) => JSON.parse(readFileSync(file, 'utf8'));
const readOptional = (file) => (file && existsSync(file) ? readFileSync(file, 'utf8') : null);

/** Strict `--name value` pairs; every value must be present. */
export function parseArgs(argv) {
  if (argv.length % 2 !== 0) throw new Error('arguments come in --name value pairs');
  const pairs = Array.from({ length: argv.length / 2 }, (_, i) => [argv[2 * i], argv[2 * i + 1]]);
  if (pairs.some(([name]) => !/^--[a-z-]+$/.test(name))) throw new Error('bad argument name');
  return Object.fromEntries(pairs.map(([name, value]) => [name.slice(2), value]));
}

const COMMANDS = {
  package: (a) => JSON.stringify(packageArtifact({
    reviewer: a.reviewer, required: a.required === 'true', verdictText: readOptional(a['verdict-file']),
    findingsText: readOptional(a['findings-file']), headSha: a.head, runId: a['run-id'], attempt: a.attempt,
  })),
  'open-findings': (a) => {
    const { state } = parseState(findSummary(normalizeComments(readJson(a.comments)))?.body);
    return JSON.stringify(openFindings(state, a.reviewer), null, 2);
  },
  update: (a) => {
    const result = update({
      comments: normalizeComments(readJson(a.comments)), manifest: readJson(a.manifest), permissions: readJson(a.permissions),
      approvers: String(a.approvers ?? '').split(',').map((s) => s.trim()).filter(Boolean), untrusted: reviewSelfEdits(readJson(a.files)), head: a.head,
    });
    if (process.env.GITHUB_OUTPUT) appendFileSync(process.env.GITHUB_OUTPUT, `comment_id=${result.commentId ?? ''}\n`);
    return result.body;
  },
};

function main(argv) {
  const [command, ...rest] = argv;
  const args = parseArgs(rest);
  if (!COMMANDS[command]) throw new Error(`unknown command ${command}`);
  if (!args.out) throw new Error('--out is required');
  writeFileSync(args.out, COMMANDS[command](args));
}

if (process.argv[1] && fileURLToPath(import.meta.url) === process.argv[1]) {
  try {
    main(process.argv.slice(2));
  } catch (error) {
    process.stderr.write(`review-summary: ${error.message}\n`);
    process.exit(2);
  }
}

