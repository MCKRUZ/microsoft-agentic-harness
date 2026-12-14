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
const apiComment = (id, login, body, over = {}) => ({
  id, user: { login, type: login.endsWith('[bot]') ? 'Bot' : 'User' }, created_at: 't', updated_at: 't', body, ...over,
});

function artifactFile(dir, reviewer, runId, head, findings, resolved = []) {
  const verdictText = `${reviewer.toUpperCase()}_VERDICT: PASS\nreason: ok`;
  const artifact = packageArtifact({ reviewer, required: true, verdictText, findingsText: JSON.stringify({ findings, resolved }), headSha: head, runId });
  const file = join(dir, `${reviewer}-${runId}.json`);
  writeFileSync(file, JSON.stringify(artifact));
  return { reviewer, runId, headSha: head, artifactFile: file };
}

const policy = { writers: ['matt'], approvers: ['matt'], untrusted: [] };

test('model text cannot inject HTML, links, table cells or @mentions', () => {
  const out = escapeText('<img src=x onerror=1> [click](javascript:x) a|b `code` @matt \\ <!-- x -->\nnext');
  for (const bad of ['<', '>', '[', ']', '|', '`', '\n', '\\']) assert.ok(!out.includes(bad), bad);
  assert.ok(!/@matt/.test(out));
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
  const reused = { ...emptyState(), next: 1, findings: [{ id: 'F3', reviewer: 'correctness', path: 'a', line: 1, class: 'x', tag: 'nit', title: 't', firstHead: 'h', lastHead: 'h', resolved: null }] };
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
  const { body } = update({ comments: [], manifest: [{ reviewer: 'security', runId: 5, headSha: 'h1', artifactFile: null, conclusion: 'success' }], head: 'h1', ...policy });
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

test('open findings for the reviewer prompt use the anchor form and skip resolved ones', () => {
  const state = { ...emptyState(), next: 3, findings: [
    { id: 'F1', reviewer: 'correctness', path: 'a.cs', line: 4, class: 'x', tag: 'nit', title: 't', firstHead: 'h', lastHead: 'h', resolved: null },
    { id: 'F2', reviewer: 'correctness', path: 'b.cs', line: 4, class: 'x', tag: 'nit', title: 't', firstHead: 'h', lastHead: 'h', resolved: { head: 'h', path: 'b.cs', line: 5 } },
  ] };
  assert.deepEqual(openFindings(state, 'correctness'), [{ id: 'F1', anchor: 'a.cs:4', class: 'x', tag: 'nit', title: 't' }]);
  assert.deepEqual(openFindings(state, 'security'), []);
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
    '--findings-file', p('findings.json'), '--head', 'h1', '--run-id', '77', '--out', p('artifact.json')]);
  writeFileSync(p('manifest.json'), JSON.stringify([{ reviewer: 'correctness', runId: 77, headSha: 'h1', artifactFile: p('artifact.json') }]));
  writeFileSync(p('comments.json'), JSON.stringify([[]]));
  writeFileSync(p('writers.json'), '[]');
  writeFileSync(p('files.json'), JSON.stringify([[{ filename: 'src/a.cs' }, { filename: 'x.yml', previous_filename: '.github/workflows/security-review.yml' }]]));
  const env = { ...process.env, GITHUB_OUTPUT: p('out.txt') };
  execFileSync(process.execPath, [SCRIPT, 'update', '--comments', p('comments.json'), '--manifest', p('manifest.json'), '--writers', p('writers.json'),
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
  writeFileSync(file, JSON.stringify({ schema: 1, reviewer: 'security', headSha: 'h1', runId: '5', status: 'no-artifact', conclusion: 'success' }));
  const { body } = update({ comments: [], manifest: [{ reviewer: 'security', runId: 5, headSha: 'h1', artifactFile: file }], head: 'h1', ...policy });
  assert.match(body, /security: no verdict/);
});
