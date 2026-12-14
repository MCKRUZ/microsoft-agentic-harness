// Tests for review-summary.mjs: the comment must survive hostile model text, keep its state across
// runs, and never trust a summary it did not post itself.
// Run: node --test .github/scripts/tests/*.test.mjs
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { existsSync, mkdtempSync, readFileSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import {
  MARKER, SUMMARY_AUTHOR, REVIEW_FILES, reviewSelfEdits, escapeText, encodeState, parseState, normalizeComments, findSummary, render, update, openFindings, parseArgs,
} from '../review-summary.mjs';
import { emptyState, packageArtifact } from '../review-findings.mjs';

const SCRIPT = fileURLToPath(new URL('../review-summary.mjs', import.meta.url));
const finding = (anchor, over = {}) => ({ anchor, class: 'null-deref', tag: 'nit', title: 'Can be null', ...over });
const at = (seconds) => new Date(Date.UTC(2026, 11, 13, 10, 0, seconds)).toISOString();
const apiComment = (id, login, body, over = {}) => ({
  id, user: { login, type: login.endsWith('[bot]') ? 'Bot' : 'User' }, created_at: at(500 + id), updated_at: at(500 + id), body, ...over,
});
const entry = (reviewer, runId, headSha, over = {}) => ({ reviewer, runId, attempt: 1, headSha, artifactFile: null, ...over });

function artifactFile(dir, reviewer, runId, head, findings, resolved = []) {
  const verdictText = `${reviewer.toUpperCase()}_VERDICT: PASS\nreason: ok`;
  const artifact = packageArtifact({ reviewer, required: true, verdictText, findingsText: JSON.stringify({ findings, resolved }), headSha: head, runId, attempt: 1 });
  const file = join(dir, `${reviewer}-${runId}.json`);
  writeFileSync(file, JSON.stringify(artifact));
  return entry(reviewer, runId, head, { artifactFile: file });
}

// Names are given at a fixed moment, before the test comments (which start at 10:08:20).
const policy = { permissions: { matt: 'write' }, approvers: ['matt'], untrusted: [], now: at(50) };

test('model text cannot inject HTML, links, table cells or @mentions', () => {
  const out = escapeText('<img src=x onerror=1> [click](javascript:x) a|b `code` @matt \\ <!-- x -->\nnext');
  for (const bad of ['<', '>', '[', ']', '|', '`', '\n', '\\']) assert.ok(!out.includes(bad), bad);
  assert.ok(!/@matt/.test(out));
  const links = escapeText('see https://evil.example and www.evil.example and #12 or a/b#34');
  assert.ok(!links.includes('://') && !/www\./.test(links) && !/#\d/.test(links));
});

test('state survives a round trip through the comment', () => {
  const dir = mkdtempSync(join(tmpdir(), 'rs-'));
  const first = update({ comments: [], manifest: [artifactFile(dir, 'correctness', 1, 'h1', [finding('a.cs:3')])], head: 'h1', ...policy });
  const posted = normalizeComments([apiComment(10, SUMMARY_AUTHOR, first.body)]);
  const { state, warning } = parseState(posted[0].body);
  assert.equal(warning, null);
  assert.deepEqual(state.findings.map((f) => f.id), ['F1']);
  const second = update({ comments: posted, manifest: [artifactFile(dir, 'correctness', 2, 'h2', [finding('b.cs:3')])], head: 'h2', ...policy });
  assert.equal(second.commentId, 10);
  assert.match(second.body, /\*\*F1\*\*/);
  assert.match(second.body, /\*\*F2\*\*/);
});

test('a summary posted by anyone but the workflow is ignored', () => {
  const forged = `${MARKER}\n<!-- rail:review-summary-state:${encodeState({ ...emptyState(), next: 50 })} -->`;
  assert.equal(findSummary(normalizeComments([apiComment(1, 'matt', forged), apiComment(2, 'mckruz-agent[bot]', forged)])), null);
});

test('an unreadable or inconsistent state restarts names and says so', () => {
  const garbage = `${MARKER}\n<!-- rail:review-summary-state:AAAA -->`;
  assert.match(parseState(garbage).warning, /could not be read/);
  const reused = { ...emptyState(), next: 1, findings: [{ id: 'F3', reviewer: 'correctness', path: 'a', line: 1, class: 'x', tag: 'nit', title: 't', firstHead: 'h', lastHead: 'h', firstSeenAt: at(1), resolved: null }] };
  assert.match(parseState(`<!-- rail:review-summary-state:${encodeState(reused)} -->`).warning, /could not be read/);
  assert.equal(parseState('no marker here').warning, null);
});

test('the comment shows open, dismissed and resolved findings and refused dismissals', () => {
  const dir = mkdtempSync(join(tmpdir(), 'rs-'));
  const first = update({ comments: [], manifest: [artifactFile(dir, 'correctness', 1, 'h1', [finding('a.cs:3'), finding('b.cs:3', { tag: 'important', class: 'race' }), finding('c.cs:1', { class: 'leak' })])], head: 'h1', ...policy });
  const comments = normalizeComments([
    apiComment(10, SUMMARY_AUTHOR, first.body),
    apiComment(11, 'matt', '/dismiss F1 didnt-matter style only'),
    apiComment(12, 'mckruz-agent[bot]', '/dismiss F2 wrong the bot disagrees'),
  ]);
  const { body } = update({ comments, manifest: [artifactFile(dir, 'correctness', 2, 'h2', [], [{ id: 'F3', anchor: 'c.cs:9' }])], head: 'h2', ...policy });
  assert.match(body, /\*\*1 open\*\* \(1 important\) · 1 dismissed · 1 resolved/);
  assert.match(body, /Dismissed \(1\)/);
  assert.match(body, /didnt-matter: style only/);
  assert.match(body, /`c\.cs:9` at `h2`/);
  assert.ok(body.includes('`/dismiss F2` by mckruz-agent&#91;bot&#93; was not counted: a bot cannot dismiss a finding.'));
});

test('a run with no artifact shows its check conclusion rather than vanishing', () => {
  const { body } = update({ comments: [], manifest: [entry('security', 5, 'h1', { conclusion: 'success' })], head: 'h1', ...policy });
  assert.match(body, /security: no findings file \(check success\)/);
  assert.match(body, /correctness: no run yet/);
});

test('a PR that edits the review gets the untrusted banner', () => {
  const body = render({ state: emptyState(), dismissals: { dismissed: {}, rejected: [] }, head: 'h', untrusted: ['.github/workflows/correctness-review.yml'] });
  assert.match(body, /This PR changes the review itself/);
});

test('pipes and backticks in a path cannot break the table', () => {
  const dir = mkdtempSync(join(tmpdir(), 'rs-'));
  const { body } = update({ comments: [], manifest: [artifactFile(dir, 'correctness', 1, 'h1', [finding('src/a|b`c.cs:3')])], head: 'h1', ...policy });
  const row = body.split('\n').find((l) => l.startsWith('| **F1**'));
  assert.equal(row.split(/(?<!\\)\|/).length, 7);
});

test('a huge state shrinks its tables instead of exceeding the comment limit', () => {
  const findings = Array.from({ length: 400 }, (_, i) => ({
    id: `F${i + 1}`, reviewer: 'correctness', path: `src/${'d'.repeat(200)}/${i}.cs`, line: 1, class: 'x', tag: 'nit',
    title: 't'.repeat(200), firstHead: 'h', lastHead: 'h', resolved: null,
  }));
  const body = render({ state: { v: 1, next: 401, runs: [], findings }, dismissals: { dismissed: {}, rejected: [] }, head: 'h' });
  assert.ok(body.length <= 65_000);
  assert.match(body, /and \d+ more/);
});

test('open findings for the reviewer prompt use the anchor form, skip resolved ones and list dismissed apart', () => {
  const state = { ...emptyState(), next: 4, dismissed: ['F3'], findings: [
    { id: 'F3', reviewer: 'correctness', path: 'c.cs', line: 1, class: 'x', tag: 'nit', title: 't', firstHead: 'h', lastHead: 'h', resolved: null },
    { id: 'F1', reviewer: 'correctness', path: 'a.cs', line: 4, class: 'x', tag: 'nit', title: 't', firstHead: 'h', lastHead: 'h', resolved: null },
    { id: 'F2', reviewer: 'correctness', path: 'b.cs', line: 4, class: 'x', tag: 'nit', title: 't', firstHead: 'h', lastHead: 'h', resolved: { head: 'h', path: 'b.cs', line: 5 } },
  ] };
  assert.deepEqual(openFindings(state, 'correctness'), {
    open: [{ id: 'F1', anchor: 'a.cs:4', class: 'x', tag: 'nit', title: 't' }],
    dismissed: [{ id: 'F3', anchor: 'c.cs:1', class: 'x', tag: 'nit', title: 't' }],
  });
  assert.deepEqual(openFindings(state, 'security'), { open: [], dismissed: [] });
});

test('arguments must come in --name value pairs', () => {
  assert.deepEqual(parseArgs(['--out', 'x']), { out: 'x' });
  assert.throws(() => parseArgs(['--out']));
  assert.throws(() => parseArgs(['out', 'x']));
});

test('the CLI packages, then updates, end to end', () => {
  const dir = mkdtempSync(join(tmpdir(), 'rs-'));
  const p = (name) => join(dir, name);
  writeFileSync(p('verdict.txt'), 'CORRECTNESS_VERDICT: BLOCK\nreason: a real defect');
  writeFileSync(p('findings.json'), JSON.stringify({ findings: [finding('a.cs:3', { tag: 'important' })] }));
  execFileSync(process.execPath, [SCRIPT, 'package', '--reviewer', 'correctness', '--required', 'true', '--verdict-file', p('verdict.txt'),
    '--findings-file', p('findings.json'), '--head', 'h1', '--run-id', '77', '--attempt', '1', '--out', p('artifact.json')]);
  writeFileSync(p('manifest.json'), JSON.stringify([entry('correctness', 77, 'h1', { attempt: '1', runId: '77', artifactFile: p('artifact.json') })]));
  writeFileSync(p('comments.json'), JSON.stringify([[]]));
  writeFileSync(p('permissions.json'), '{}');
  writeFileSync(p('files.json'), JSON.stringify([[{ filename: 'src/a.cs' }, { filename: 'x.yml', previous_filename: '.github/workflows/security-review.yml' }]]));
  const env = { ...process.env, GITHUB_OUTPUT: p('out.txt') };
  execFileSync(process.execPath, [SCRIPT, 'update', '--comments', p('comments.json'), '--manifest', p('manifest.json'), '--permissions', p('permissions.json'),
    '--approvers', 'matt', '--files', p('files.json'), '--head', 'h1', '--out', p('body.md')], { env });
  const body = readFileSync(p('body.md'), 'utf8');
  assert.ok(body.startsWith(MARKER));
  assert.match(body, /correctness: \*\*BLOCK\*\*/);
  assert.match(body, /This PR changes the review itself\*\* \(\.github\/workflows\/security-review\.yml\)/);
  assert.match(readFileSync(p('out.txt'), 'utf8'), /^comment_id=$/m);
});

test('the CLI exits 2 on an unknown command', () => {
  assert.throws(() => execFileSync(process.execPath, [SCRIPT, 'nope', '--out', 'x'], { stdio: 'pipe' }), (e) => e.status === 2);
});

test('every review file exists, so a rename cannot silently drop it from the banner list', () => {
  for (const path of REVIEW_FILES) assert.ok(existsSync(fileURLToPath(new URL(`../../../${path}`, import.meta.url))), path);
  assert.deepEqual(reviewSelfEdits([{ filename: 'src/a.cs' }]), []);
});

test('an artifact cannot claim the no-artifact status for itself', () => {
  const dir = mkdtempSync(join(tmpdir(), 'rs-'));
  const file = join(dir, 'a.json');
  writeFileSync(file, JSON.stringify({ schema: 1, reviewer: 'security', headSha: 'h1', runId: '5', attempt: '1', status: 'no-artifact', conclusion: 'success' }));
  const { body } = update({ comments: [], manifest: [entry('security', 5, 'h1', { artifactFile: file })], head: 'h1', ...policy });
  assert.match(body, /security: no verdict/);
});

test('an artifact that does not match its run, or is too large, is reported instead of failing the summary', () => {
  const dir = mkdtempSync(join(tmpdir(), 'rs-'));
  const wrong = artifactFile(dir, 'correctness', 1, 'h1', [finding('a.cs:1')]);
  const big = join(dir, 'big.json');
  writeFileSync(big, 'x'.repeat(1_000_001));
  const { body } = update({ comments: [], manifest: [{ ...wrong, headSha: 'h2' }, entry('security', 2, 'h2', { artifactFile: big })], head: 'h2', ...policy });
  assert.match(body, /correctness review's artifact did not match the run it came from/);
  assert.match(body, /security review's artifact was too large to read/);
  assert.match(body, /\*\*0 open\*\*/);
});

test('a forged state with markup in a stored path is refused as a whole', () => {
  const forged = {
    ...emptyState(), next: 2,
    findings: [{ id: 'F1', reviewer: 'correctness', path: 'a.cs\n\n@octocat [x](https://evil) <img src=x>', line: 1, class: 'x', tag: 'nit', title: 't', firstHead: 'h', lastHead: 'h', firstSeenAt: at(1), resolved: null }],
  };
  const body = `${MARKER}\n<!-- rail:review-summary-state:${encodeState(forged)} -->`;
  assert.match(parseState(body).warning, /could not be read/);
  const { body: rendered } = update({ comments: normalizeComments([apiComment(1, SUMMARY_AUTHOR, body)]), manifest: [], head: 'h', ...policy });
  assert.ok(!rendered.includes('@octocat') && !rendered.includes('<img'));
});

test('a dismissed finding claims no new report: the same kind elsewhere gets a new, open name', () => {
  const dir = mkdtempSync(join(tmpdir(), 'rs-'));
  const first = update({ comments: [], manifest: [artifactFile(dir, 'correctness', 1, 'h1', [finding('a.cs:3')])], head: 'h1', ...policy });
  const comments = normalizeComments([apiComment(10, SUMMARY_AUTHOR, first.body), apiComment(11, 'matt', '/dismiss F1 wrong false alarm')]);
  const second = update({ comments, manifest: [artifactFile(dir, 'correctness', 2, 'h2', [finding('a.cs:300', { title: 'A real deref' })])], head: 'h2', ...policy });
  assert.match(second.body, /\*\*1 open\*\* \(0 important\) · 1 dismissed/);
  assert.match(second.body, /\| \*\*F2\*\* \| nit \| A real deref/);
  assert.deepEqual(parseState(second.body).state.dismissed, ['F1']);
});

test('a dismissal whose write access could not be checked says so', () => {
  const dir = mkdtempSync(join(tmpdir(), 'rs-'));
  const first = update({ comments: [], manifest: [artifactFile(dir, 'correctness', 1, 'h1', [finding('a.cs:3')])], head: 'h1', ...policy });
  const comments = normalizeComments([apiComment(10, SUMMARY_AUTHOR, first.body), apiComment(11, 'dev', '/dismiss F1 wrong no')]);
  const { body } = update({ comments, manifest: [], head: 'h1', ...policy, permissions: { dev: 'error' } });
  assert.match(body, /its write access could not be checked/);
});

test('refused dismissals are capped, so a flood of comments cannot break the summary', () => {
  const flood = Array.from({ length: 500 }, (_, i) => apiComment(100 + i, `user${i}`, '/dismiss F1 wrong spam'));
  const { body } = update({ comments: normalizeComments(flood), manifest: [], head: 'h', ...policy });
  assert.match(body, /and 480 earlier \/dismiss comment\(s\) not counted/);
  assert.ok(body.length < 65_000);
});
