// Tests for review-gate.mjs: the gate trusts only its own check runs for its memory, applies the
// design's pass rule row by row, and fails closed when a lookup fails.
// Run: node --test .github/scripts/tests/*.test.mjs
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdtempSync, readFileSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import {
  CHECK_NAME, emptyGateState, encodeGateState, parseGateState, priorState, openBreakers, decide, checkRun, evaluate,
} from '../review-gate.mjs';
import { emptyState, packageArtifact } from '../review-findings.mjs';

const SCRIPT = fileURLToPath(new URL('../review-gate.mjs', import.meta.url));
const APP = 6203872;
const HEAD = 'a'.repeat(40);
const at = (seconds) => new Date(Date.UTC(2026, 11, 14, 10, 0, seconds)).toISOString();
const PR = 42;
const run = (id, state, over = {}) => ({ id, name: CHECK_NAME, app: { id: APP }, external_id: `pr-${state.pr}`, output: { text: encodeGateState(state) }, ...over });
const gateState = (floor, summary = emptyState(), pr = PR) => ({ v: 1, pr, floor, summary });
const asRun = (id, check) => ({ id, ...check, app: { id: APP } });
const docs = [[{ filename: 'documentation/a.md', status: 'modified' }]];
const workflow = [[{ filename: '.github/workflows/ci.yml', status: 'modified' }]];
const noBreaker = { open: false, numbers: [], unknown: false };
const finished = ['correctness', 'security'].map((reviewer, i) => ({ reviewer, runId: String(100 + i), attempt: '1', headSha: HEAD, conclusion: 'success', artifactFile: null }));
const storedFinding = (id, tag, over = {}) => ({
  id, reviewer: 'correctness', path: 'a.cs', line: 1, class: 'x', tag, title: 't', firstHead: 'h', lastHead: 'h', firstSeenAt: at(1), resolved: null, ...over,
});

function artifactEntry(dir, reviewer, runId, head, findings) {
  const verdictText = `${reviewer.toUpperCase()}_VERDICT: PASS\nreason: ok`;
  const artifact = packageArtifact({ reviewer, required: true, verdictText, findingsText: JSON.stringify({ findings }), headSha: head, runId, attempt: 1 });
  const file = join(dir, `${reviewer}-${runId}.json`);
  writeFileSync(file, JSON.stringify(artifact));
  return { reviewer, runId, attempt: 1, headSha: head, artifactFile: file };
}

const inputs = (over = {}) => ({
  mode: 'observe', appId: APP, pr: PR, head: HEAD, priorRuns: [], files: docs, changedFiles: 1, comments: [], manifest: finished,
  permissions: {}, approvers: ['matt'], breakers: noBreaker, now: at(50), ...over,
});

// A state the step-3 gate wrote during its dry run against PR #1134: it has no `seen` list, and every
// PR that already has gate runs carries states like it, which nobody can delete.
const STEP3_STATE = '<!-- rail:review-gate-state:RY9Ba4QwFIT/y5xTSNRsmtx72HOP4sGaZzeg0b4ktov438u6hd6GmY+Bb8cGpwRWhlOqbgTGaVkYTgqkMs893+H2PyjSTz4Dl5jg2h1MW6BvYjgkGgqHfMc5Xz0cGltLY5WpjIFAnzPNa4aDgsCNev9+6+FAWllpG69tY43WWkt56V+Nr3R1aZraaPthR+kJAin3uSQ4xCW/MH2VwOQhsBH7MGS4WKZJwPOyruRPiTFEH+JnemN+aD2BYYnDVFJY4rM5un8Qru0EfEhzSOlx0nbH8Qs= -->';

test('a state the step-3 gate wrote still reads, with an empty list of shown heads', () => {
  const state = parseGateState(STEP3_STATE);
  assert.ok(state, 'a step-3 state must parse, or every PR with gate runs stops');
  assert.deepEqual([state.pr, state.seen], [1134, []]);
  assert.equal(priorState([run(1, state)], APP, 1134).state.pr, 1134);
});

test('the state round-trips through a check run, and a malformed one is refused', () => {
  const state = { ...gateState(1, { ...emptyState(), next: 2, findings: [storedFinding('F1', 'nit')] }), seen: [{ head: HEAD, fingerprint: 'f'.repeat(40), at: at(1) }] };
  assert.deepEqual(parseGateState(`text before\n${encodeGateState(state)}`), state);
  assert.deepEqual(parseGateState(encodeGateState(gateState(1))), { ...gateState(1), seen: [] }, 'a state without `seen` reads as none shown');
  assert.equal(parseGateState(encodeGateState({ ...state, seen: [{ head: HEAD, fingerprint: 'short', at: at(1) }] })), null);
  assert.equal(parseGateState(encodeGateState({ ...state, seen: 'none' })), null);
  assert.equal(parseGateState(encodeGateState(gateState(3))), null);
  assert.equal(parseGateState(encodeGateState(gateState(0, emptyState(), 'x'))), null);
  assert.equal(parseGateState(encodeGateState({ ...gateState(0), summary: { ...emptyState(), next: 1, findings: [storedFinding('F4', 'nit')] } })), null);
  assert.equal(parseGateState('<!-- rail:review-gate-state:AAAA -->'), null);
  assert.equal(parseGateState(undefined), null);
});

test('memory comes only from the Gate App\'s own runs: newest findings, highest floor', () => {
  const older = run(10, gateState(2));
  const newer = run(30, gateState(1, { ...emptyState(), next: 2, findings: [storedFinding('F1', 'nit')] }));
  const forgedByActions = run(99, gateState(0, { ...emptyState(), next: 9 }), { app: { id: 15368 } });
  const forgedName = run(98, gateState(0), { name: 'review-gate-copy' });
  const { state, warning } = priorState([[older], [forgedByActions, newer, forgedName]], APP, PR);
  assert.equal(warning, null);
  assert.equal(state.floor, 2, 'a force-pushed-away run still holds the floor');
  assert.equal(state.summary.next, 2, 'the newest of our own runs supplies the findings');
});

test('a commit shared with another PR lends it nothing: findings and floor stay per PR', () => {
  const mine = run(10, gateState(1, { ...emptyState(), next: 2, findings: [storedFinding('F1', 'important')] }));
  const theirsAtSameCommit = run(20, gateState(0, emptyState(), 7));
  const relabelled = { ...run(30, gateState(0, emptyState(), 7)), external_id: `pr-${PR}` };
  const { state } = priorState([mine, theirsAtSameCommit, relabelled], APP, PR);
  assert.deepEqual([state.pr, state.floor, state.summary.findings.map((f) => f.id)], [PR, 1, ['F1']]);
});

test('no earlier run starts clean; an unreadable run of our own stops the gate', () => {
  assert.deepEqual(priorState([], APP, PR), { state: emptyGateState(PR), hold: 0, warning: null });
  const broken = [{ id: 5, name: CHECK_NAME, app: { id: APP }, external_id: `pr-${PR}`, output: { text: 'truncated' } }];
  assert.throws(() => priorState(broken, APP, PR), /cannot read its own earlier check run 5; this is a gate bug/);
});

test('a short list of the PR\'s commits holds this run at 2 but does not raise the remembered floor', () => {
  const { state, hold, warning } = priorState([run(1, gateState(0))], APP, PR, { complete: false });
  assert.deepEqual([state.floor, hold], [0, 2]);
  assert.match(warning, /fewer of this PR's commits or force pushes/);
  const short = evaluate(inputs({ memoryComplete: false }));
  assert.equal(short.tier, 2);
  assert.match(short.check.output.summary, /held at tier 2 for this run/);
  assert.equal(parseGateState(short.check.output.text).floor, 0);
  assert.equal(evaluate(inputs({ priorRuns: [asRun(1, short.check)] })).tier, 0, 'the next complete run is back at the true tier');
});

test('breakers: only open, labelled issues count; a failed lookup assumes one is open', () => {
  const issues = [[
    { number: 7, state: 'open', labels: [{ name: 'rails:breaker' }] },
    { number: 8, state: 'closed', labels: [{ name: 'rails:breaker' }] },
    { number: 9, state: 'open', labels: [{ name: 'rails:breaker' }], pull_request: {} },
    { number: 10, state: 'open', labels: [{ name: 'bug' }] },
  ]];
  assert.deepEqual(openBreakers(issues), { open: true, numbers: [7], unknown: false });
  assert.deepEqual(openBreakers([]), noBreaker);
  assert.deepEqual(openBreakers(null), { open: true, numbers: [], unknown: true });
});

test('the pass rule, row by row (design doc table)', () => {
  const clean = emptyState();
  const withImportant = { ...emptyState(), next: 3, findings: [storedFinding('F1', 'important'), storedFinding('F2', 'nit')] };
  const dismissed = { ...withImportant, dismissed: ['F1'] };
  const resolved = { ...emptyState(), next: 2, findings: [storedFinding('F1', 'important', { resolved: { head: 'h2', path: 'a.cs', line: 2 } })] };
  const row = (over) => decide({ tier: 1, breakers: noBreaker, manifest: finished, summary: clean, ...over });

  assert.deepEqual([row({ manifest: [finished[0]] }).result, row({ manifest: [finished[0]] }).title], ['failure', 'Waiting for the security review to finish']);
  assert.equal(row({ manifest: [] }).title, 'Waiting for the correctness and security review to finish');
  assert.deepEqual([row({ summary: withImportant }).result, row({ summary: withImportant }).title], ['failure', 'Open important finding: F1']);
  assert.equal(row({ summary: dismissed }).result, 'success', 'a dismissed important finding no longer blocks');
  assert.equal(row({ summary: resolved }).result, 'success', 'a resolved important finding no longer blocks');
  assert.equal(row({ tier: 0 }).result, 'success');
  assert.equal(row({ tier: 1 }).result, 'success');
  assert.deepEqual([row({ tier: 2 }).result, row({ tier: 2 }).title], ['failure', 'Tier 2 needs a sign-off']);
  assert.equal(row({ tier: 2, signoff: { valid: true } }).result, 'success');
});

test('an open breaker makes tier 0 count as tier 1, so the agent may not merge it alone', () => {
  const calm = decide({ tier: 0, breakers: noBreaker, manifest: finished, summary: emptyState() });
  const tripped = decide({ tier: 0, breakers: { open: true, numbers: [7], unknown: false }, manifest: finished, summary: emptyState() });
  assert.deepEqual([calm.effectiveTier, calm.agentMayMerge], [0, true]);
  assert.deepEqual([tripped.effectiveTier, tripped.agentMayMerge, tripped.result], [1, false, 'success']);
});

test('observe mode is always neutral; enforce mode posts only success or failure', () => {
  const base = { head: HEAD, tier: 1, reasons: ['r'], breakers: noBreaker, state: gateState(1) };
  assert.equal(checkRun({ ...base, mode: 'observe', decision: decide({ tier: 1, breakers: noBreaker, manifest: finished, summary: emptyState() }) }).external_id, `pr-${PR}`);
  const pass = decide({ tier: 1, breakers: noBreaker, manifest: finished, summary: emptyState() });
  const fail = decide({ tier: 1, breakers: noBreaker, manifest: [], summary: emptyState() });
  for (const decision of [pass, fail]) assert.equal(checkRun({ ...base, mode: 'observe', decision }).conclusion, 'neutral');
  assert.equal(checkRun({ ...base, mode: 'enforce', decision: pass }).conclusion, 'success');
  assert.equal(checkRun({ ...base, mode: 'enforce', decision: fail }).conclusion, 'failure');
  assert.match(checkRun({ ...base, mode: 'observe', decision: fail }).output.title, /^Observe mode, would fail: Waiting/);
  assert.throws(() => checkRun({ ...base, mode: 'off', decision: pass }), /unknown mode/);
});

test('a hostile file name cannot inject markup into the check run', () => {
  const decision = decide({ tier: 1, breakers: noBreaker, manifest: finished, summary: emptyState() });
  const check = checkRun({ mode: 'observe', head: HEAD, tier: 1, reasons: ['not plain docs: <img src=x> [a](https://evil) @octocat'], breakers: noBreaker, decision, state: gateState(1) });
  assert.ok(!/<img|\]\(|@octocat|:\/\//.test(check.output.summary));
  assert.equal(check.name, CHECK_NAME);
  assert.equal(check.head_sha, HEAD);
});

test('the floor holds: a PR that once touched a workflow stays tier 2 after reverting it', () => {
  const first = evaluate(inputs({ files: workflow }));
  assert.equal(first.tier, 2);
  const second = evaluate(inputs({ files: docs, priorRuns: [asRun(1, first.check)] }));
  assert.equal(second.tier, 2);
  assert.match(second.check.output.summary, /held at tier 2/);
});

test('a failed file lookup is tier 2 for this run but does not raise the stored floor', () => {
  const failed = evaluate(inputs({ files: null }));
  assert.equal(failed.tier, 2);
  assert.match(failed.check.output.summary, /could not list the changed files/);
  assert.equal(parseGateState(failed.check.output.text).floor, 0);
  const truncated = evaluate(inputs({ changedFiles: 5 }));
  assert.equal(truncated.tier, 2, 'a cut-short file list fails closed');
});

test('finding names carry across gate runs through the check run, not the comment', () => {
  const dir = mkdtempSync(join(tmpdir(), 'rg-'));
  const first = evaluate(inputs({ manifest: [artifactEntry(dir, 'correctness', 1, HEAD, [{ anchor: 'a.cs:3', class: 'leak', tag: 'important', title: 'Leaks' }]), finished[1]] }));
  assert.match(first.check.output.title, /would fail: Open important finding: F1/);
  const second = evaluate(inputs({
    priorRuns: [asRun(1, first.check)],
    manifest: [artifactEntry(dir, 'correctness', 2, HEAD, [{ anchor: 'b.cs:3', class: 'race', tag: 'nit', title: 'Racy' }]), finished[1]],
  }));
  const summary = parseGateState(second.check.output.text).summary;
  assert.deepEqual(summary.findings.map((f) => f.id), ['F1', 'F2']);
  assert.match(second.check.output.title, /F1/, 'silence never closes the important finding');
});

test('tier 2: the gate shows the fingerprint, then passes on a sign-off it can bind to that head', () => {
  const fp = 'f'.repeat(40);
  const fingerprint = { head: HEAD, base: 'b'.repeat(40), fingerprint: fp, commits: [{ sha: HEAD, parents: ['b'.repeat(40)], conflict: false }] };
  const writer = { matt: 'write' };
  const first = evaluate(inputs({ mode: 'enforce', files: workflow, fingerprint, permissions: writer, now: at(10) }));
  assert.deepEqual([first.check.conclusion, first.check.output.title], ['failure', 'Tier 2 needs a sign-off']);
  assert.ok(first.check.output.summary.includes(`needed: an approver comments \`/signoff ${fp}\``));
  assert.ok(first.body.includes(`\`/signoff ${fp}\``), 'the fingerprint is copyable from the summary comment');
  assert.deepEqual(parseGateState(first.check.output.text).seen, [{ head: HEAD, fingerprint: fp, at: at(10) }]);

  const signed = [{ id: 5, user: { login: 'matt', type: 'User' }, created_at: at(20), updated_at: at(20), body: `/signoff ${fp}` }];
  const comments = signed.map((c) => ({ id: c.id, login: c.user.login, isBot: false, createdAt: c.created_at, updatedAt: c.updated_at, body: c.body }));
  const second = evaluate(inputs({ mode: 'enforce', files: workflow, fingerprint, permissions: writer, comments, priorRuns: [asRun(1, first.check)], now: at(30) }));
  assert.equal(second.check.conclusion, 'success');
  assert.match(second.check.output.summary, /\*\*Sign-off:\*\* given by matt/);
  assert.match(second.check.output.summary, /may merge this on its own:\*\* no/);

  const noFingerprint = evaluate(inputs({ mode: 'enforce', files: workflow, permissions: writer, comments, priorRuns: [asRun(1, first.check)], now: at(30) }));
  assert.equal(noFingerprint.check.conclusion, 'failure', 'a failed fingerprint fails closed');
  assert.match(noFingerprint.check.output.summary, /could not fingerprint this head/);
  assert.match(noFingerprint.check.output.summary, /> `\/signoff` by matt was not counted/);
  assert.deepEqual(parseGateState(noFingerprint.check.output.text).seen, parseGateState(first.check.output.text).seen, 'history is kept');
});

test('below tier 2 the sign-off is neither asked for nor shown', () => {
  const fingerprint = { head: HEAD, base: 'b'.repeat(40), fingerprint: 'f'.repeat(40), commits: [] };
  const result = evaluate(inputs({ fingerprint }));
  assert.match(result.check.output.summary, /\*\*Sign-off:\*\* not needed/);
  assert.ok(!result.body.includes('/signoff'));
  assert.deepEqual(parseGateState(result.check.output.text).seen, [], 'a fingerprint never shown is not remembered as shown');
});

test('the CLI evaluates end to end and fails on a bad head or missing memory file', () => {
  const dir = mkdtempSync(join(tmpdir(), 'rg-'));
  const p = (name) => join(dir, name);
  writeFileSync(p('runs.json'), '[[]]');
  writeFileSync(p('files.json'), JSON.stringify(docs));
  writeFileSync(p('comments.json'), '[[]]');
  writeFileSync(p('manifest.json'), JSON.stringify(finished));
  writeFileSync(p('permissions.json'), '{}');
  writeFileSync(p('breakers.json'), '[[]]');
  const args = ['evaluate', '--mode', 'observe', '--app-id', String(APP), '--pr', String(PR), '--head', HEAD, '--prior-runs', p('runs.json'),
    '--memory-complete', 'true', '--files', p('files.json'),
    '--changed-files', '1', '--comments', p('comments.json'), '--manifest', p('manifest.json'), '--permissions', p('permissions.json'),
    '--approvers', 'matt', '--signoff-approvers', 'matt', '--fingerprint', p('missing-fingerprint.json'), '--breakers', p('breakers.json'), '--out-dir', dir];
  execFileSync(process.execPath, [SCRIPT, ...args], { env: { ...process.env, GITHUB_OUTPUT: p('out.txt') } });
  const check = JSON.parse(readFileSync(p('check.json'), 'utf8'));
  assert.deepEqual([check.conclusion, check.output.title], ['neutral', 'Observe mode, would pass: Tier 0: both reviews finished and no important finding is open']);
  assert.match(readFileSync(p('body.md'), 'utf8'), /^<!-- rail:review-summary -->/);
  assert.match(readFileSync(p('out.txt'), 'utf8'), /^tier=0\ncomment_id=$/m);
  const fails = (over) => assert.throws(() => execFileSync(process.execPath, [SCRIPT, ...args.map((v, i) => over[args[i - 1]] ?? v)], { stdio: 'pipe' }), (e) => e.status === 2);
  fails({ '--head': 'main' });
  fails({ '--prior-runs': p('missing.json') });
  fails({ '--app-id': 'x' });
  fails({ '--pr': '0' });
  fails({ '--memory-complete': 'maybe' });
});
