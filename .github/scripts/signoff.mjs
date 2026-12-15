// signoff.mjs: Matt's sign-off on a tier-2 PR, bound to a fingerprint of the PR's own changes
// (#987 step 4; the design is in documentation/design/987-review-gate-proposal.md, "Blocker 2").
//
// The gate shows the fingerprint of the change it judged (fingerprint.sh), and an approver signs off
// by commenting `/signoff <fingerprint>`. The sign-off holds while three things stay true:
//   1. the PR's fingerprint is still the one signed, so its own changes have not moved;
//   2. the head the approver saw (the newest head the gate had shown with that fingerprint before the
//      comment) is still in the PR's history, so no force push rewrote it;
//   3. every commit since that head is a merge that git could have made by itself, with no conflict to
//      resolve. A patch-id ignores where in a file a change sits, so a commit that moves a signed line
//      to another place with the same surrounding lines keeps the fingerprint; and a resolution can
//      change what the PR does while leaving the fingerprint as it was.
// So an update-from-main merge that does not touch the PR's changes keeps the sign-off, and any other
// commit needs a fresh one. Every input is data the workflow fetched; comments are untrusted text.

export const FINGERPRINT = /^[0-9a-f]{40}$/;
const SHA = /^[0-9a-f]{40}$/;
const COMMAND = /^[ \t]*\/signoff\b[ \t]*(\S*)/i;
const MAX_SEEN = 50; // keeps the gate state well inside a check run's 65,535 characters

const isSeen = (e) => e && SHA.test(e.head) && FINGERPRINT.test(e.fingerprint) && typeof e.at === 'string' && !Number.isNaN(Date.parse(e.at));
/** A state's list of the heads the gate has shown, or null when it is malformed. Missing means none. */
export const readSeen = (seen) => (seen === undefined ? [] : Array.isArray(seen) && seen.every(isSeen) ? seen : null);

/** fingerprint.sh's output for this head, or null when it is missing, malformed or for another head. */
export function readFingerprint(raw, head) {
  const ok = raw && raw.head === head && SHA.test(raw.base ?? '') && (raw.fingerprint === '' || FINGERPRINT.test(raw.fingerprint))
    && Array.isArray(raw.commits) && raw.commits.every((c) => c && SHA.test(c.sha) && typeof c.conflict === 'boolean'
      && Array.isArray(c.parents) && c.parents.every((p) => SHA.test(p)));
  return ok ? { head, fingerprint: raw.fingerprint || null, commits: raw.commits } : null;
}

/** The heads shown so far, plus this one the first time it is shown; the newest MAX_SEEN are kept. */
export function recordSeen(seen, current, now) {
  if (!current?.fingerprint || seen.some((e) => e.head === current.head && e.fingerprint === current.fingerprint)) return seen;
  return [...seen, { head: current.head, fingerprint: current.fingerprint, at: now }].slice(-MAX_SEEN);
}

/** Every /signoff comment: the first line names the command. Bots and edited comments are refused. */
export function parseSignoffs(comments) {
  return comments.flatMap((c) => {
    const match = COMMAND.exec(c.body.split(/\r?\n/, 1)[0]);
    if (!match) return [];
    const base = { id: c.id, login: c.login, at: c.createdAt, fingerprint: match[1].toLowerCase() };
    if (c.isBot) return [{ ...base, problem: 'it was posted by a bot' }];
    if (c.updatedAt && c.updatedAt !== c.createdAt) return [{ ...base, problem: 'the comment was edited; post a new one' }];
    if (!FINGERPRINT.test(base.fingerprint)) return [{ ...base, problem: 'it does not name a 40-character fingerprint' }];
    return [base];
  });
}

/** The commits reachable from `from` inside the PR's commit graph (the merge base excluded). */
function reachable(commits, from) {
  const bySha = new Map(commits.map((c) => [c.sha, c]));
  const seen = new Set();
  const stack = [from];
  while (stack.length) {
    const sha = stack.pop();
    if (seen.has(sha) || !bySha.has(sha)) continue;
    seen.add(sha);
    stack.push(...bySha.get(sha).parents);
  }
  return seen;
}

function judgeOne(signoff, { seen, current }) {
  if (signoff.fingerprint !== current.fingerprint) return 'it signs a different fingerprint; the PR changed since';
  const at = Date.parse(signoff.at);
  const shown = seen.filter((e) => e.fingerprint === signoff.fingerprint && Date.parse(e.at) <= at).sort((a, b) => Date.parse(a.at) - Date.parse(b.at)).at(-1);
  if (!shown) return 'the gate had not shown this fingerprint when it was posted';
  if (shown.head === current.head) return null;
  const sinceHead = reachable(current.commits, current.head);
  if (!sinceHead.has(shown.head)) return `the head it was given for (${shown.head.slice(0, 7)}) is no longer in this PR's history`;
  const before = reachable(current.commits, shown.head);
  const added = current.commits.filter((c) => sinceHead.has(c.sha) && !before.has(c.sha));
  const edit = added.find((c) => c.parents.length < 2);
  if (edit) return `commit ${edit.sha.slice(0, 7)} since then changed the PR; only a clean merge from the base keeps a sign-off`;
  const conflict = added.find((c) => c.conflict);
  return conflict ? `merge ${conflict.sha.slice(0, 7)} since then resolved a conflict` : null;
}

/**
 * Whether the PR is signed off. `approvers` are the logins allowed to sign off; `writers` those with
 * write access now; `unchecked` those whose access could not be checked. `current` is
 * readFingerprint's result. Returns { valid, by, rejected: [{login, fingerprint, problem}] }.
 */
export function checkSignoff({ comments, approvers, writers, unchecked = [], seen, current }) {
  const lower = (list) => list.map((l) => l.toLowerCase());
  const [may, write, error] = [lower(approvers), lower(writers), lower(unchecked)];
  const rejected = [];
  for (const s of parseSignoffs(comments).reverse()) {
    const login = s.login.toLowerCase();
    const problem = s.problem
      ?? (!may.includes(login) ? 'they are not an approver (RAILS_SIGNOFF_APPROVERS)' : null)
      ?? (error.includes(login) ? 'their write access could not be checked this run' : null)
      ?? (!write.includes(login) ? 'they do not have write access' : null)
      ?? (!current?.fingerprint ? 'the gate could not fingerprint this head; comment /gate to retry' : null)
      ?? judgeOne(s, { seen, current });
    if (!problem) return { valid: true, by: s.login, fingerprint: s.fingerprint, rejected };
    rejected.push({ login: s.login, fingerprint: s.fingerprint, problem });
  }
  return { valid: false, by: null, fingerprint: null, rejected };
}
