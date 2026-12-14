// Tests for review-findings.mjs. The dangerous directions: a finding closing without a fix or a
// human decision, a name (F2) pointing at a different finding after a push, and a dismissal
// counted from someone who may not make it.
// Run: node --test .github/scripts/tests/*.test.mjs
import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  packageArtifact, validateArtifact, cleanReviewerOutput, mergeRun, emptyState, parseDismiss, applyDismissals, isStoredFinding, isStoredRun, LIMITS,
} from '../review-findings.mjs';

const finding = (anchor, over = {}) => ({ anchor, class: 'null-deref', tag: 'nit', title: 'Can be null', ...over });
const verdict = (v, reason = 'reason: fine') => `CORRECTNESS_VERDICT: ${v}\n${reason}\n`;
// Run n starts n seconds after a fixed moment; comments are dated against the same clock.
const at = (seconds) => new Date(Date.UTC(2026, 11, 13, 10, 0, seconds)).toISOString();
const facts = (over = {}) => ({ reviewer: 'correctness', headSha: 'abc', runId: 1, attempt: 1, ...over });

function runOf(runId, findings, resolved = [], over = {}) {
  const artifact = packageArtifact({
    reviewer: 'correctness', required: true, verdictText: verdict('PASS'),
    findingsText: JSON.stringify({ findings, resolved }), headSha: `sha${runId}`, runId, attempt: 1, ...over,
  });
  return validateArtifact(JSON.parse(JSON.stringify(artifact)), {
    reviewer: artifact.reviewer, headSha: artifact.headSha, runId: Number(runId), attempt: Number(artifact.attempt),
  });
}

const ids = (state) => state.findings.map((f) => f.id);
// The gate names a run's new findings when it merges the run; here, one second per run id.
const merge = (state, run, dismissed = []) => mergeRun(state, run, { dismissed, seenAt: at(Number(run.runId)) });

test('a packaged artifact survives JSON and validation with every finding intact', () => {
  const run = runOf(7, [finding('src/A.cs:10'), finding('src/B.cs:3', { tag: 'important', class: 'race' })], [{ id: 'F1', anchor: 'src/A.cs:12' }]);
  assert.equal(run.findings.length, 2);
  assert.deepEqual(run.findings[0], { path: 'src/A.cs', line: 10, class: 'null-deref', tag: 'nit', title: 'Can be null' });
  assert.deepEqual(run.resolved, [{ id: 'F1', path: 'src/A.cs', line: 12 }]);
  assert.equal(run.dropped, 0);
  assert.equal(run.status, 'completed');
});

test('run IDs match whether the API gives a number and the shell a string', () => {
  const artifact = packageArtifact({ reviewer: 'correctness', required: true, verdictText: verdict('PASS'), findingsText: '{}', headSha: 'abc', runId: '123', attempt: '2' });
  assert.equal(validateArtifact(artifact, facts({ runId: 123, attempt: 2 })).runId, '123');
});

test('an artifact from another run, attempt, reviewer or head is refused', () => {
  const artifact = packageArtifact({ reviewer: 'correctness', required: true, verdictText: verdict('PASS'), findingsText: '{}', headSha: 'abc', runId: 1, attempt: 1 });
  assert.equal(validateArtifact(artifact, facts()).status, 'completed');
  assert.throws(() => validateArtifact(artifact, facts({ runId: 2 })));
  assert.throws(() => validateArtifact(artifact, facts({ attempt: 2 })));
  assert.throws(() => validateArtifact(artifact, facts({ reviewer: 'security' })));
  assert.throws(() => validateArtifact(artifact, facts({ headSha: 'def' })));
  assert.throws(() => validateArtifact(artifact, facts({ attempt: 'x' })));
  assert.throws(() => validateArtifact({ ...artifact, schema: 2 }, facts()));
});

test('status comes from the verdict file the shell read, and only a completed run carries findings', () => {
  const base = { reviewer: 'correctness', findingsText: JSON.stringify({ findings: [finding('a.cs:1')] }), headSha: 'h', runId: 1 };
  assert.equal(packageArtifact({ ...base, required: false, verdictText: null }).status, 'not-required');
  assert.equal(packageArtifact({ ...base, required: true, verdictText: null }).status, 'no-verdict');
  assert.equal(packageArtifact({ ...base, required: true, verdictText: 'garbage' }).status, 'no-verdict');
  const provisional = packageArtifact({ ...base, required: true, verdictText: verdict('BLOCK', 'reason: PROVISIONAL - did not finish') });
  assert.equal(provisional.status, 'incomplete');
  assert.equal(provisional.findings.length, 0);
  assert.equal(packageArtifact({ ...base, required: true, verdictText: verdict('BLOCK') }).verdict, 'BLOCK');
  assert.equal(packageArtifact({ ...base, reviewer: 'security', required: true, verdictText: 'SECURITY_VERDICT: PASS\nok' }).verdict, 'PASS');
});

test('a missing or broken findings file is reported, not treated as "no findings"', () => {
  const base = { reviewer: 'correctness', required: true, verdictText: verdict('PASS'), headSha: 'h', runId: 1 };
  assert.equal(packageArtifact({ ...base, findingsText: null }).findingsError, 'missing');
  assert.equal(packageArtifact({ ...base, findingsText: '{not json' }).findingsError, 'invalid-json');
});

test('malformed model output is dropped and counted', () => {
  const out = cleanReviewerOutput({
    findings: [
      finding('no-line'), finding('a.cs:0'), finding('a.cs:5', { tag: 'critical' }), finding('a.cs:5', { class: 'Not Kebab' }),
      finding('a.cs:5', { title: '   ' }), finding(' lead.cs:5'), finding('x\ny.cs:5'), finding('ok.cs:5'),
    ],
    resolved: [{ id: 'F0', anchor: 'a.cs:1' }, { id: 'F3', anchor: 'nope' }, { id: 'F3', anchor: 'a.cs:2' }],
  });
  assert.equal(out.findings.length, 1);
  assert.equal(out.resolved.length, 1);
  assert.equal(out.dropped, 9);
});

test('each run is capped and long titles are clipped', () => {
  const many = Array.from({ length: LIMITS.findingsPerRun + 5 }, (_, i) => finding(`a.cs:${i + 1}`, { title: 'x'.repeat(500) }));
  const out = cleanReviewerOutput({ findings: many });
  assert.equal(out.findings.length, LIMITS.findingsPerRun);
  assert.equal(out.findings[0].title.length, LIMITS.title);
});

test('names are never reused: new findings continue from the highest name ever given', () => {
  const first = merge(emptyState(), runOf(1, [finding('a.cs:1'), finding('b.cs:1')]));
  assert.deepEqual(ids(first), ['F1', 'F2']);
  const second = merge(first, runOf(2, [finding('c.cs:1')], [{ id: 'F1', anchor: 'a.cs:2' }, { id: 'F2', anchor: 'b.cs:2' }]));
  assert.deepEqual(ids(second), ['F1', 'F2', 'F3']);
  const third = merge(second, runOf(3, [finding('a.cs:9')]));
  assert.deepEqual(ids(third), ['F1', 'F2', 'F3', 'F4']);
  assert.equal(new Set(ids(third)).size, ids(third).length);
});

test('a finding reported again after a push keeps its name and follows its line', () => {
  const first = merge(emptyState(), runOf(1, [finding('a.cs:10')]));
  const second = merge(first, runOf(2, [finding('a.cs:14', { tag: 'important' })]));
  assert.deepEqual(ids(second), ['F1']);
  assert.equal(second.findings[0].line, 14);
  assert.equal(second.findings[0].tag, 'important');
  assert.equal(second.findings[0].firstHead, 'sha1');
  assert.equal(second.findings[0].lastHead, 'sha2');
});

test('a finding is never downgraded by a later report', () => {
  const first = merge(emptyState(), runOf(1, [finding('a.cs:10', { tag: 'important' })]));
  assert.equal(merge(first, runOf(2, [finding('a.cs:10', { tag: 'nit' })])).findings[0].tag, 'important');
});

test('silence never closes a finding', () => {
  const first = merge(emptyState(), runOf(1, [finding('a.cs:10')]));
  const quiet = merge(first, runOf(2, []));
  assert.equal(quiet.findings[0].resolved, null);
});

test('only the reviewer that raised a finding can resolve it', () => {
  const first = merge(emptyState(), runOf(1, [finding('a.cs:10')]));
  const security = validateArtifact(
    packageArtifact({ reviewer: 'security', required: true, verdictText: 'SECURITY_VERDICT: PASS\nok', findingsText: JSON.stringify({ resolved: [{ id: 'F1', anchor: 'a.cs:11' }] }), headSha: 's', runId: 9, attempt: 1 }),
    facts({ reviewer: 'security', headSha: 's', runId: 9 }),
  );
  assert.equal(merge(first, security).findings[0].resolved, null);
});

test('an incomplete run neither resolves nor adds findings', () => {
  const first = merge(emptyState(), runOf(1, [finding('a.cs:10')]));
  const incomplete = runOf(2, [finding('b.cs:1')], [{ id: 'F1', anchor: 'a.cs:11' }], { verdictText: verdict('BLOCK', 'reason: PROVISIONAL') });
  const merged = merge(first, incomplete);
  assert.deepEqual(ids(merged), ['F1']);
  assert.equal(merged.findings[0].resolved, null);
  assert.equal(merged.runs[0].status, 'incomplete');
});

test('resolving F1 and reporting a same-kind finding in one run opens a new name', () => {
  const first = merge(emptyState(), runOf(1, [finding('a.cs:10')]));
  const second = merge(first, runOf(2, [finding('a.cs:30')], [{ id: 'F1', anchor: 'a.cs:10' }]));
  assert.deepEqual(ids(second), ['F1', 'F2']);
  assert.deepEqual(second.findings[0].resolved, { head: 'sha2', path: 'a.cs', line: 10 });
  assert.equal(second.findings[1].resolved, null);
});

test('merging the same run attempt twice changes nothing', () => {
  const run = runOf(1, [finding('a.cs:10')]);
  const once = merge(emptyState(), run);
  assert.equal(merge(once, run), once);
});

test('a re-run of a failed review is merged: same run id, new attempt', () => {
  const failed = runOf(1, [], [], { verdictText: verdict('BLOCK', 'reason: PROVISIONAL') });
  const rerun = runOf(1, [finding('a.cs:10')], [], { attempt: 2 });
  const merged = merge(merge(emptyState(), failed), rerun);
  assert.deepEqual(merged.runs.map((r) => r.status), ['completed', 'incomplete']);
  assert.deepEqual(ids(merged), ['F1']);
});

test('the state cap drops the oldest resolved findings, never an open one', () => {
  const opened = Array.from({ length: LIMITS.stateFindings }, (_, i) => finding(`f${i}.cs:1`));
  const chunks = Array.from({ length: Math.ceil(opened.length / LIMITS.findingsPerRun) }, (_, i) => opened.slice(i * LIMITS.findingsPerRun, (i + 1) * LIMITS.findingsPerRun));
  const full = chunks.reduce((state, chunk, i) => merge(state, runOf(i + 1, chunk)), emptyState());
  assert.equal(full.findings.length, LIMITS.stateFindings);
  const resolveTwo = merge(full, runOf(100, [], [{ id: 'F1', anchor: 'f0.cs:1' }, { id: 'F2', anchor: 'f1.cs:1' }]));
  const withNew = merge(resolveTwo, runOf(101, [finding('new.cs:1')]));
  assert.equal(withNew.findings.length, LIMITS.stateFindings);
  assert.ok(withNew.findings.every((f) => f.resolved === null || f.id === 'F2'));
  assert.ok(!ids(withNew).includes('F1'));
  const overflow = merge(withNew, runOf(102, [finding('more.cs:1'), finding('more2.cs:1')]));
  assert.equal(overflow.findings.filter((f) => f.resolved === null).length, LIMITS.stateFindings + 1);
});

test('/dismiss is read from the first line only, with a known disposition and a reason', () => {
  assert.deepEqual(parseDismiss('/dismiss f2 Wrong  it reads the cached copy'), { id: 'F2', disposition: 'wrong', reason: 'it reads the cached copy' });
  assert.equal(parseDismiss('/dismiss F2 wrong'), null);
  assert.equal(parseDismiss('/dismiss F2 nah because'), null);
  assert.equal(parseDismiss('please /dismiss F2 wrong x'), null);
  assert.equal(parseDismiss('hello\n/dismiss F2 wrong x'), null);
  assert.equal(parseDismiss('/dismiss F0 wrong x'), null);
});

const state = () => merge(emptyState(), runOf(1, [finding('a.cs:1'), finding('b.cs:1', { tag: 'important', class: 'race' })]));
const policy = { writers: ['matt', 'dev'], approvers: ['matt'] };
const comment = (id, login, body, over = {}) => ({ id, login, isBot: false, createdAt: at(500 + id), updatedAt: at(500 + id), body, ...over });

test('a dismissal counts only from a human with write access in an unedited comment', () => {
  const result = applyDismissals(state(), [
    comment(1, 'mckruz-agent[bot]', '/dismiss F1 wrong bot says so'),
    comment(2, 'someone', '/dismiss F1 wrong drive-by'),
    comment(3, 'dev', '/dismiss F1 wrong changed later', { updatedAt: at(900) }),
    comment(4, 'helper', '/dismiss F1 wrong flagged bot', { isBot: true }),
    comment(5, 'dev', 'just chatting'),
  ], policy);
  assert.deepEqual(result.dismissed, {});
  assert.deepEqual(result.rejected.map((r) => r.commentId), [1, 2, 3, 4]);
});

test('an important finding needs an approver; a nit needs only write access', () => {
  const result = applyDismissals(state(), [
    comment(1, 'Dev', '/dismiss F1 didnt-matter style only'),
    comment(2, 'dev', '/dismiss F2 intentional by design'),
    comment(3, 'matt', '/dismiss F2 intentional by design'),
  ], policy);
  assert.deepEqual(Object.keys(result.dismissed).sort(), ['F1', 'F2']);
  assert.equal(result.dismissed.F2.by, 'matt');
  assert.equal(result.rejected[0].problem, 'an important finding needs an approver');
});

test('the last valid dismissal wins, and unknown or resolved findings are refused', () => {
  const resolved = merge(state(), runOf(2, [], [{ id: 'F1', anchor: 'a.cs:2' }]));
  const result = applyDismissals(resolved, [
    comment(1, 'matt', '/dismiss F2 wrong first'),
    comment(2, 'matt', '/dismiss F2 intentional second'),
    comment(3, 'matt', '/dismiss F9 wrong missing'),
    comment(4, 'matt', '/dismiss F1 wrong already fixed'),
  ], policy);
  assert.equal(result.dismissed.F2.disposition, 'intentional');
  assert.deepEqual(result.rejected.map((r) => r.problem), ['no such finding', 'already resolved']);
});

test('a dismissal posted before a finding was reported does not count, even if the name matches', () => {
  // The state was lost and names restarted: an old "/dismiss F1" meant a different finding.
  const fresh = merge(emptyState(), runOf(50, [finding('b.cs:1', { class: 'sql-injection' })]));
  const result = applyDismissals(fresh, [comment(1, 'matt', '/dismiss F1 wrong old decision', { createdAt: at(10), updatedAt: at(10) })], policy);
  assert.deepEqual(result.dismissed, {});
  assert.equal(result.rejected[0].problem, 'posted before this finding was reported');
});

test('dismissal age compares times, not strings: a comment with milliseconds in the same second counts', () => {
  const run = runOf(1, [finding('a.cs:1')]);
  const state = mergeRun(emptyState(), run, { seenAt: '2026-12-13T10:00:01Z' });
  const late = comment(1, 'matt', '/dismiss F1 wrong no', { createdAt: '2026-12-13T10:00:01.500Z', updatedAt: '2026-12-13T10:00:01.500Z' });
  assert.deepEqual(Object.keys(applyDismissals(state, [late], policy).dismissed), ['F1']);
});

test('a stored finding or run passes only the checks fresh output passes', () => {
  const good = merge(emptyState(), runOf(1, [finding('a.cs:1')]));
  assert.ok(good.findings.every(isStoredFinding) && good.runs.every(isStoredRun));
  const f = good.findings[0];
  for (const bad of [{ path: 'a\nb.cs' }, { class: 'Bad Class' }, { tag: 'critical' }, { title: 'x'.repeat(201) }, { firstSeenAt: 'soon' }, { resolved: { path: 'a.cs' } }]) {
    assert.equal(isStoredFinding({ ...f, ...bad }), false, JSON.stringify(bad));
  }
  assert.equal(isStoredRun({ ...good.runs[0], dropped: -1 }), false);
});

test('a /dismiss posted while a run is still going cannot reach a finding that run creates', () => {
  // Names are given when the gate merges the run, after it finishes. A comment from before that
  // moment named some earlier finding, even if the state was lost and the same name came back.
  const state = mergeRun(emptyState(), runOf(2, [finding('b.cs:1', { class: 'sql-injection' })]), { seenAt: at(600) });
  const midRun = comment(1, 'matt', '/dismiss F1 wrong about the old one', { createdAt: at(400), updatedAt: at(400) });
  assert.deepEqual(applyDismissals(state, [midRun], policy).dismissed, {});
  assert.throws(() => mergeRun(emptyState(), runOf(3, []), {}));
});
