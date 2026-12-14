// Tests for signoff.mjs: a sign-off survives an update-from-main merge that leaves the PR's own
// changes alone, and nothing else: a changed fingerprint, a conflict-resolving merge, a force push,
// a sign-off posted before the gate showed the fingerprint, or one from the wrong person.
// Run: node --test .github/scripts/tests/*.test.mjs
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { checkSignoff, parseSignoffs, readFingerprint, readSeen, recordSeen } from '../signoff.mjs';

const sha = (c) => c.repeat(40);
const FP = sha('f');
const OTHER_FP = sha('e');
const at = (seconds) => new Date(Date.UTC(2026, 11, 14, 10, 0, seconds)).toISOString();
const comment = (body, over = {}) => ({ id: 1, login: 'matt', isBot: false, createdAt: at(20), updatedAt: at(20), body, ...over });
const signoff = (fp = FP, over = {}) => comment(`/signoff ${fp}`, over);

// The PR's commits from the merge base: c1 → c2 (the head Matt saw) → m1, a clean merge of main
// (sha 7) → m2, a merge that resolved a conflict with main (sha 8) → m3, another clean merge (sha a)
// → c4, an ordinary commit.
const [C1, C2, M1, M2, M3, C4, MAIN1, MAIN2, MAIN3, BASE] = ['1', '2', '3', '4', '5', '6', '7', '8', 'a', '9'].map(sha);
const commits = [
  { sha: C1, parents: [BASE], conflict: false },
  { sha: C2, parents: [C1], conflict: false },
  { sha: M1, parents: [C2, MAIN1], conflict: false },
  { sha: M2, parents: [M1, MAIN2], conflict: true },
  { sha: M3, parents: [M2, MAIN3], conflict: false },
  { sha: C4, parents: [M3], conflict: false },
];
const graphTo = (head) => commits.slice(0, commits.findIndex((c) => c.sha === head) + 1);
const current = (head, fingerprint = FP) => ({ head, fingerprint, commits: graphTo(head) });
const shownAtC2 = [{ head: C2, fingerprint: FP, at: at(10) }];
const judge = (over = {}) => checkSignoff({
  comments: [signoff()], approvers: ['Matt'], writers: ['matt'], seen: shownAtC2, current: current(C2), ...over,
});

test('a sign-off on the head the gate showed is valid, and names who gave it', () => {
  assert.deepEqual(judge(), { valid: true, by: 'matt', fingerprint: FP, rejected: [] });
});

test('a clean update-from-main merge keeps the sign-off', () => {
  assert.equal(judge({ current: current(M1) }).valid, true);
});

test('a merge that resolved a conflict voids it, even when the fingerprint is unchanged', () => {
  const result = judge({ current: current(M2) });
  assert.equal(result.valid, false);
  assert.match(result.rejected[0].problem, /merge 4444444 since then resolved a conflict/);
});

test('a conflict merge from BEFORE the signed head does not void it', () => {
  const seen = [{ head: M2, fingerprint: FP, at: at(10) }];
  assert.equal(judge({ seen, current: current(M3) }).valid, true);
});

test('any ordinary commit since the signed head voids it, even one that keeps the fingerprint', () => {
  // patch-id ignores hunk positions: a line moved to another spot with the same context keeps the
  // fingerprint (found in review: `X: 1` moved between two identical YAML blocks kept 562264…).
  const seen = [{ head: M3, fingerprint: FP, at: at(10) }];
  assert.match(judge({ seen, current: current(C4) }).rejected[0].problem, /commit 6666666 since then changed the PR/);
  assert.match(judge({ current: current(M2) }).rejected[0].problem, /resolved a conflict/, 'clean merges before the conflict do not hide it');
});

test('a change to the PR\'s own diff voids it', () => {
  assert.match(judge({ current: current(M1, OTHER_FP) }).rejected[0].problem, /different fingerprint/);
});

test('a sign-off posted before the gate showed that fingerprint does not count', () => {
  const seen = [{ head: C2, fingerprint: FP, at: at(30) }];
  assert.match(judge({ seen }).rejected[0].problem, /had not shown this fingerprint/);
  assert.match(judge({ seen: [] }).rejected[0].problem, /had not shown this fingerprint/);
});

test('a force push that drops the signed head voids it', () => {
  const rewritten = { head: sha('5'), fingerprint: FP, commits: [{ sha: sha('5'), parents: [BASE], conflict: false }] };
  assert.match(judge({ current: rewritten }).rejected[0].problem, /no longer in this PR's history/);
});

test('only an approver with write access counts; a failed access check is said plainly', () => {
  assert.match(judge({ approvers: ['someone'] }).rejected[0].problem, /not an approver/);
  assert.match(judge({ writers: [] }).rejected[0].problem, /do not have write access/);
  assert.match(judge({ writers: [], unchecked: ['matt'] }).rejected[0].problem, /could not be checked/);
});

test('bots, edited comments and malformed fingerprints are refused; only the first line counts', () => {
  assert.match(judge({ comments: [signoff(FP, { isBot: true })] }).rejected[0].problem, /bot/);
  assert.match(judge({ comments: [signoff(FP, { updatedAt: at(40) })] }).rejected[0].problem, /edited/);
  assert.match(judge({ comments: [comment('/signoff abc123')] }).rejected[0].problem, /40-character/);
  assert.deepEqual(parseSignoffs([comment(`looks good\n/signoff ${FP}`)]), []);
  assert.equal(parseSignoffs([comment(`  /SIGNOFF ${FP.toUpperCase()}`)])[0].fingerprint, FP);
});

test('without a fingerprint for this head nothing can be signed', () => {
  assert.match(judge({ current: null }).rejected[0].problem, /could not fingerprint/);
  assert.match(judge({ current: { ...current(C2), fingerprint: null } }).rejected[0].problem, /could not fingerprint/);
});

test('one valid sign-off is enough; refusals are listed newest first', () => {
  const comments = [signoff(), signoff(OTHER_FP, { id: 2, createdAt: at(25), updatedAt: at(25) }), comment('/signoff nope', { id: 3, login: 'eve' })];
  const result = judge({ comments });
  assert.equal(result.valid, true);
  assert.deepEqual(result.rejected.map((r) => r.login), ['eve', 'matt']);
});

test('fingerprint.sh output is accepted only for this head and in its exact shape', () => {
  const raw = { head: C2, base: BASE, fingerprint: FP, commits: graphTo(C2) };
  assert.deepEqual(readFingerprint(raw, C2), { head: C2, fingerprint: FP, commits: graphTo(C2) });
  assert.equal(readFingerprint({ ...raw, fingerprint: '' }, C2).fingerprint, null, 'an empty diff has nothing to sign');
  assert.equal(readFingerprint(raw, M1), null);
  assert.equal(readFingerprint({ ...raw, fingerprint: 'xyz' }, C2), null);
  assert.equal(readFingerprint({ ...raw, commits: [{ sha: C1, parents: ['main'], conflict: false }] }, C2), null);
  assert.equal(readFingerprint(null, C2), null);
});

test('the gate records each head it shows once, keeps the newest 50, and never an empty fingerprint', () => {
  const once = recordSeen([], current(C2), at(10));
  assert.deepEqual(recordSeen(once, current(C2), at(20)), once);
  assert.equal(recordSeen([], { ...current(C2), fingerprint: null }, at(10)).length, 0);
  assert.equal(recordSeen([], null, at(10)).length, 0);
  const many = Array.from({ length: 60 }, (_, i) => ({ head: i.toString(16).padStart(40, '0'), fingerprint: FP, at: at(i % 60) }));
  const kept = recordSeen(many, current(C2), at(59));
  assert.equal(kept.length, 50);
  assert.equal(kept.at(-1).head, C2);
  assert.deepEqual(readSeen(undefined), []);
  assert.equal(readSeen([{ head: C2 }]), null);
});
