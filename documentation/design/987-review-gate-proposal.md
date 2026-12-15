# Review gate redesign: what to borrow from pr-review-crew (#987)

Status: built (2026-12-15), as decided by Matt on 2026-12-13 (see "Decisions"). Issue: #987.
Steps 1-6 merged as #1136, #1137, #1138, #1139, #1140 and #1148; the gate runs in enforce mode and
main's ruleset requires `review-gate` from the Gate App. Fingerprint check: on the shakedown PR #1146
the gate printed the fingerprint computed locally (`642b5585...`), accepted Matt's `/signoff` for it,
and refused it once a later commit changed the PR ("it signs a different fingerprint"). The earlier
experiment on 73 merges flagged all 6 conflict-resolving merges and none of the 67 clean ones.

This note answers the issue's three structural blockers. For each idea taken from Anthropic's
`pr-review-crew` it says whether the idea fits, what it would replace, what it costs and what could
go wrong. Every claim about the crew carries one of three labels:

- **Verified**: read in its code.
- **Documented**: stated in its README, not checked in code.
- **Inferred**: my reasoning, not checked anywhere.

Upstream source, pinned: [`anthropics/claude-quickstarts/pr-review-crew` at `e8af19b8`][crew]
(MIT License, Copyright (c) 2023 Anthropic). Files read: `README.md`, `ci/README.md`, `ci/state.py`,
`ci/gate.yml`, `triage.py`. No upstream code is copied here; the ideas are credited where they are used.

## Recommendation

1. **Replace inline review threads with one summary comment per PR.** Findings get stable names
   (F1, F2, ...) and are closed by a `/dismiss F2 <reason>` command. Nothing needs "resolving", so
   blocker 1 goes away. So does the problem of `[Nit]` threads blocking merges.
2. **Have our own GitHub App publish the tier gate as a check, computed by a workflow that always
   runs from `main`.** Neither a workflow on a branch nor Matt's token could then forge it. It also
   stops the PR's own copy of the scripts from grading the PR. This Gate App is not the agent's
   identity: the agent gets a second App (see "Decisions").
3. **Make the tier and the sign-off requirement one-way:** across pushes they can rise but never fall.
   Compute them from GitHub's own list of changed files, including the old names of renamed files.
4. **Port the crew's path rules for tiers, adapted to this repo.** Docs only: tier 0. Prompts,
   skills, agent and rules Markdown (including `.claude/rules`, `.claude/skills` and
   `.claude/agents`), tests, lockfiles: tier 1. Tier 2 is the CODEOWNERS paths (`.github/`,
   `.claude/settings.json`, `.claude/hooks/`, `scripts/rails/`, `infra/`, and the auth, identity,
   security and migrations folders), plus `CLAUDE.md`, `AGENTS.md` and `.gitmodules`. A model may
   raise a tier but never lower it.
5. **Do not adopt the crew's approval counting as Matt's sign-off.** It binds approvals to the
   exact head commit, so it reproduces blocker 2, and on this solo repo it can never count Matt.
   Keep the issue's own answer instead: a sign-off comment from a configured approver, bound to a
   fingerprint of the PR's own changes. The App gate checks it.

## What could go wrong (read this before deciding)

1. **The agent can act as Matt (the biggest risk).** The agent's `gh` is authenticated as Matt
   (stated in `.claude/hooks/human-only-guard.ps1`). Anything Matt can post, the agent can post too:
   a sign-off comment, a `/dismiss`, an approval. The App makes the *check* unforgeable, but not the
   human inputs it reads. Today a local hook is the only thing that stops the agent, and it does
   not cover a PowerShell session or a script the agent writes. Searching the guard for
   `review|approve` found no rule about approvals (a search, so unverified). Before enforcement,
   either the guard must also deny sign-off comments, `/dismiss` and `gh pr review --approve`, or the
   agent must work under its own identity (decision 1 below).
2. **The Gate App's private key becomes the master key to every gate.** Anyone holding it can post
   a green check on any PR. The crew keeps it in an environment that only the default branch may
   use and pins every action by commit (**Documented**, `ci/gate.yml` header). We do the same: the
   key lives only in the `crew-gate` environment, whose branch policy allows `main` alone. That is
   also why the agent's identity is a separate App. One App for both would put the gate's key on
   the laptop, where any agent could use it to post a passing gate. We still need a plan for
   rotating the key.
3. **More moving parts can wedge PRs.** The gate is a `workflow_run` that runs after the review
   workflow. If that chain does not fire, the required check stays pending and nothing merges. That
   fails closed, which is safe, but it is a new way for every PR to get stuck. The crew notes a
   window of a few seconds in which a just-dismissed approval can still count, or a waiting check
   lands after the result (**Documented**, `ci/README.md` "What the check guards against").
4. **This changes a frozen interface.** It retires three rows of RAILS.md "Review conventions":
   Finding marker, Severity tag and Disposition. `scripts/rails/lib/review-parsers.mjs` and the
   telemetry must change in the same PR.
5. **GitHub's line view loses the findings.** A summary comment lists `path:line` for each finding,
   but the findings no longer sit on the diff lines.
6. **The crew has gaps of its own; we should not copy them.** A force push resets its count
   (**Documented**). It reads who wrote a commit from the email address, which anyone can fake.
   GitHub lists at most 250 commits of a PR (**Documented**, `ci/gate.yml` header).

## The three blockers

### Blocker 1: the Actions token could not resolve review threads

**Verdict: the crew removes the need to resolve threads.** It does not use an App to resolve
them.

- The crew posts one comment per PR and updates it on each push, newest push on top
  (**Verified**, `comment()` in `ci/state.py`). It never opens review threads.
- A finding is set aside with a comment whose first line is `/crew dismiss B2` plus a reason. Only
  someone with write access may do this. Bots cannot, and an edited comment does not count
  (**Documented**, `ci/README.md` "Dismissing a finding"; the code is `dismissed_by()` and `dismiss()`
  in `ci/state.py`). A dismissal never lowers how many people must approve.
- Findings keep their names across pushes: B2 stays B2 and new ones continue from the last number
  (**Documented**).
- **Fit for us:** a `Disposition: <fixed|wrong|intentional|didnt-matter>` line moves from a thread
  reply into a `/dismiss` comment. `[Important]` findings may still be closed only on Matt's word.
- **It also fixes "model omission reads as fixed".** The crew keeps a finding open until its proof
  test passes on a later head (**Documented**). Our reviewers write no proof tests, so the rule
  becomes: a finding stays open until a later review says *fixed* and names the line, or a human
  dismisses it. Silence never closes a finding (**Inferred**).
- **Where it reads findings from matters.** The gate should take findings from the artifact of the
  review run it has checked, as the crew does (**Verified**, `gate()` checks the run's workflow
  path, head SHA and branch). It should not read a comment, because any workflow can post as
  `github-actions[bot]`. That also fixes the #981 finding "any bot comment carrying the marker
  counts as the deep review ran".
- **Why the token failed, as a hypothesis only:**

  ```
  CAUSE:     the posting job ran with `contents: read` (verified on rails/review-tiers:
             deep-review.yml and security-review.yml grant `contents: read, pull-requests: write`),
             and resolving a conversation may need write access to the repository (Inferred)
  CONTROL:   NONE MEASURED
  COVERAGE:  would explain the one error seen on 3fee18c4; not tested
  ```

  The recommendation does not depend on this, because the summary-comment design never resolves a
  thread.

### Blocker 2: the update-to-main merge voids a sign-off bound to the head commit

**Verdict: the crew does not solve this, and adopting it as-is would reproduce the blocker.**

- The crew counts an approval only when `commit_id == head` (**Verified**, `approvals()` in
  `ci/state.py`). An approval of an older head never counts.
- Its one concession is narrower. It ignores GitHub's signed "Update branch" merges (made by
  `web-flow`) when deciding *who wrote* the PR (**Verified**, `settle()`). It does not keep an
  approval alive across them.
- This repo's live ruleset has `strict_required_status_checks_policy: true` and
  `dismiss_stale_reviews_on_push: true`. The repository also has `allow_update_branch: false`
  (both **Verified** with `gh api`, 2026-12-13). Updates here are therefore ordinary pushes, and any
  push dismisses approvals.
- **What the crew does give us is the one-way floor.** A later push never lowers the required count:
  `comment()`, `gate()` and `on_commit()` all take the maximum of the earlier marks (**Verified**).
- **Keep the issue's answer for the sign-off itself.** Bind it to a fingerprint of the PR's own
  changes, not the commit id, and require the full 40-character value. Which fingerprint to use is
  still an open question:
  - A plain hash of `git diff $(git merge-base main HEAD) HEAD` is stable across an update merge
    only when `main` changed none of the PR's files. If `main` edits the same files, the line
    numbers in the hunk headers and the context lines shift. The hash then changes even though the
    PR's own edits did not.
  - `git patch-id --stable` over that diff ignores line numbers and whitespace, so it is the
    candidate to test.
  - Either way, a merge that resolves conflicts changes the PR's edits and should ask for a fresh
    sign-off.

  All of this was **Inferred** when written. The test below settled it before step 4 was built.

  **Tested 2026-12-14 (Verified).** Every merge of `main` into a branch in this repository's history
  (73 merges) was replayed. For each merge, the fingerprint of the PR's own changes before it
  (`merge-base..head`) was compared with the one after it (`main..merge`). Each diff used
  `--binary --full-index --no-renames --no-ext-diff --no-textconv`.

  | Merge | Count | patch-id, 3 context lines, `--verbatim` | patch-id, no context (`-U0`) | Plain hash of the diff |
  | --- | --- | --- | --- | --- |
  | `main` changed none of the PR's files | 48 | unchanged in 48 | unchanged in 48 | unchanged in 48 |
  | `main` changed the PR's files, merged cleanly | 19 | unchanged in 19 | unchanged in 19 | **changed in 19** |
  | A conflict resolved by hand | 6 | changed in 6 | **unchanged in 2** | changed in 6 |

  - The plain hash fails: it would demand a fresh sign-off after every harmless update.
  - `-U0` ignores where a change sits: an added line moved elsewhere in its file keeps the
    fingerprint. It also missed 2 of the 6 resolved conflicts.
  - **Chosen:** `git diff … <merge-base> <head> | git patch-id --verbatim`, with 3 context lines.
    `--verbatim` counts whitespace, which matters in YAML and Python. Two different binary files
    give different fingerprints, because `--full-index` puts each blob's full id in the diff.
  - It changed on all 6 resolved conflicts here, but a sample of 6 proves nothing in general. So the
    gate also checks every merge commit added since the sign-off, and one whose tree differs from
    git's own automatic merge (`git merge-tree`) voids the sign-off.
  - **That conflict check, tested on the same 73 merges (Verified, 2026-12-14).** It flagged all 6
    resolved conflicts, including the 2 that kept the `-U0` fingerprint, and none of the 67 clean
    merges. In all 6, `git merge-tree` itself stopped on a textual conflict (exit 1), so none was a
    false alarm. A merge with more than two parents is treated as a conflict, since this check
    cannot replay it.
  - **Built in step 4.** The gate shows the fingerprint on a tier-2 PR. An approver signs off with
    `/signoff <fingerprint>`. The sign-off is bound to the newest head the gate had shown with that
    fingerprint before the comment. It stays valid while the fingerprint is unchanged, that head is
    still in the PR's history, and every commit since it is a merge with no conflict resolved. Review
    found why the last rule must cover ordinary commits too: a patch-id ignores where in a file a
    change sits, so moving a signed line to another spot with the same surrounding lines keeps the
    fingerprint. So any new commit other than a clean update-from-main merge, and any force push, needs
    a fresh sign-off. The gate remembers the last 50 heads it showed.
    If a sign-off's head has dropped out of that list, the sign-off no longer counts and a fresh one
    is needed.
- **A merge queue is an alternative, possibly unavailable here.** A queue makes "must be up to
  date" unnecessary, and the crew supports one (**Documented**, "Merge queues"). This repository is
  owned by a user account (**Verified**, `owner.type=User`). I believe GitHub offers merge queues only
  on organisation-owned repositories, but I have **not checked** this against GitHub's docs.

### Blocker 3: the owner's identity in an org-owned clone

**Verdict: the crew's pattern fits, and it matches what #979 already does.**

- The crew reads its reviewers from a configured list, and counts only people with write, maintain
  or admin access as GitHub reports it (**Verified**, `settings()` in `triage.py` and `can_write()` in
  `ci/state.py`). It never uses `repository_owner`.
- **Fit:** reuse `RAILS_OVERRIDE_APPROVERS` (or a sibling `RAILS_SIGNOFF_APPROVERS`) and check
  write access at decision time, as the crew does.
- **The solo-repo catch.** The crew counts only "people with write access who wrote none of the
  commits; the person who opened it never counts" (**Documented** and **Verified**, `settle()` and
  `approvals()`). The last 10 merged PRs were all opened by `MCKRUZ` (**Verified**), and GitHub
  refuses self-approval in any case. So a GitHub approval from Matt can never count here unless the
  agent opens PRs under another identity (decision 1).

## Each idea, with its cost

| Idea | Fits #987? | Replaces | Cost | Main risk |
| --- | --- | --- | --- | --- |
| Tier gate as an App-owned check, computed from `main` | Yes | A commit status posted with the Actions token, which any workflow or Matt's token can post | A GitHub App (checks: write, pull requests: read), its key in a `main`-only environment, pinned actions, one more workflow | Key custody; the `workflow_run` chain can wedge PRs if it does not fire |
| One-way floor on tier and sign-off | Yes | Recomputing the tier from scratch on each push | Store the floor where a force push cannot erase it | Must not copy the crew's force-push reset |
| One summary comment, `/dismiss` | Yes | Inline threads, thread resolution, the marker/disposition rows | Rewrite `review-parsers.mjs` and the telemetry; extend the human-only guard to `/dismiss` | Findings lose their line anchors in GitHub's view |
| Path rules from `triage.py` | Yes, adapted | `tier-rules.mjs` on `rails/review-tiers` | Port the rules (the old branch has 57 tests to reuse) | Too narrow: a risky change lands in tier 0. Copied verbatim: too broad (see "What does not port") |
| Head-bound approval counting | **No** | Nothing | — | Reproduces blocker 2; can never count Matt |

### Why the gate must be an App check (blocker-adjacent)

- The crew's README states the threat plainly. People cannot create check runs; only apps can.
  But every workflow runs as the same GitHub Actions app, so anyone who can push a branch can add a
  workflow that sets the same check (**Documented**, `ci/README.md` "What the check guards against").
- A commit status is weaker still: anyone with write access can post one, including the agent
  through Matt's token. The human-only guard denies this today, but only for the agent, and only
  through the commands it recognises.
- The crew's fix: `gate.yml` runs on `workflow_run` and checks out only the default branch. It holds
  the App key in an environment called `crew-gate` and refuses any run that is not the review
  workflow on one PR at its current head and branch (**Verified**, `ci/gate.yml` and `gate()`). The
  required check is then pinned to the App as its source. This answers #981's finding that "the deep
  review is graded by the PR's own copy".
- The crew also has an observe mode. Its check is neutral and changes nothing, so a team can watch
  for weeks before enforcing (**Documented**). We should use the same mode for the shakedown.

### How `triage.py` sets the tier and the number of approvers (Verified)

**The tier** is computed by `tier_of()`, low, medium or high, using the first rule that applies:

1. Any changed file in a critical area: **high**. Critical means the team's list plus an
   always-critical list that no setting can remove: CI files (a list imported from `sandbox.py`,
   which I did not read), `CODEOWNERS`, `CLAUDE.md`,
   `AGENTS.md`, `.claude/**`, the crew's own folder and config, and `.gitmodules`. Without a team
   list it falls back to generic patterns. These are file and folder names containing `oauth`,
   `authn`, `authz`, `authentication`, `authorization`, `permission`, `payment`, `billing`,
   `secret` or `credential`. They also include `**/auth`, `**/auth/**`, `**/auth.*`, `**/auth_*`,
   `**/*_auth.*`, `**/*-auth.*`, `**/migrations/**` and `**/.env*`.
2. Markdown that is not docs: **medium**. This covers `prompts/**`, `*prompt*`, `skills/**`,
   `agents/**`, `rules/**`, `*instructions*`, `templates/**`, `src/**`, `CLAUDE*` (`NEVER_DOCS`).
3. An edit to an existing test: **medium**.
4. Files no agent reads (lockfiles, generated or binary files, symlinks, submodules): **medium**.
5. Docs only: **low**. Tests only: **medium**, because "merged test code runs in CI".
6. Otherwise a model is asked for the worst outcome: outage, money or data, access, one feature, or
   cosmetic. A severe answer gives **medium**; only a critical area makes a change high. Low needs
   all of the following:
   - the model said cosmetic;
   - it read the whole diff;
   - nothing unread and no test touched;
   - code proved no logic changed. That proof is a Python syntax-tree comparison, or, in the
     optional "model" setting, the change is at most 100 lines.
7. No model answer: **medium**. If the classifier never finished, a critical area gives high and
   anything else gives medium.

The model reads the diff as data, never the PR's title or description (`message()`).

**The approver count** comes from `approvers()`: high needs 2; low with a clean review needs 0;
everything else needs 1, "any doubt, an error or a missing answer among them". `floor()` then
forces 2 whenever GitHub's own file list, old names of renamed files included, touches a critical
area. It also forces 2 when that list is cut short (GitHub stops at 3,000 files).

**What ports to this repo:**

- Low becomes tier 0, medium tier 1 and high tier 2.
- The always-critical list maps onto our CODEOWNERS paths.
- `NEVER_DOCS` fixes the #981 finding that `prompts/` was rated as docs.
- "Tests only is medium" fixes "a brand-new test is tier 0" by removing tier 0 for tests entirely.
- `floor()` closes the rename loophole.

**What does not port:**

- The import graph and the `logic_unchanged` syntax-tree check work only on Python. On C# they
  always answer "not shown", which is safe but means no code change could ever reach tier 0.
  That is the right outcome here anyway.
- **The lists themselves have to be re-cut for this repo. Copied verbatim, they would put almost
  nothing in tier 0.**
  - The default docs list is `docs/**` plus some well-known file names. This repo keeps its docs
    under `documentation/**`, and much of that is HTML, which the crew counts as code.
  - Every `.claude/**` change is always critical, so routine edits to rules or skills would need
    Matt's tier-2 sign-off. We narrow it to the CODEOWNERS paths under `.claude/` (settings and
    hooks); other `.claude/**` Markdown is tier 1 (recommendation 4).
  - The `*agent*` pattern in `NEVER_DOCS` probably also catches paths such as
    `documentation/agentic-harness-course/` (**Inferred**: it depends on `matches()` in
    `sandbox.py`, which I did not read).
- The crew lets a model *lower* a change to low under strict conditions. #987 says a model may only
  raise, and I recommend keeping that.
- The find, prove and fix crew itself (bubblewrap sandbox, pytest proofs, patches) is out of scope.

## The other #987 findings

| #981 finding | Addressed by the crew's pattern? |
| --- | --- |
| Deep review graded by the PR's own copy | Yes: the gate runs from `main` and treats the run's artifact as untrusted (Verified) |
| Model omission reads as "fixed" | Yes, adapted: silence never closes a finding (Inferred) |
| New test files as tier 0 | Yes: tests are never tier 0 (Verified) |
| `prompts/` rated as docs | Yes: `NEVER_DOCS` (Verified) |
| A bot comment with the marker counts as "deep review ran" | Yes: read the checked run's artifact and the App's own marks, filtered by app slug (Verified, `mark_on()`) |
| `[Nit]`/`[Pre-existing]` threads block merges | Yes: no threads (by design) |
| `correctness-review` computes its tier without the security signal | Indirectly: one gate computes the tier and every reader takes the gate's mark (Inferred) |
| Workflow output injection, ruleset apply order, revert path, circuit breaker, the `workflow_run` concurrency group, admin-merge before apply | No: still ours to fix |

## Decisions

Matt decided all three on 2026-12-13:

1. **Identity: (b).** The agent opens PRs and commits under its own identity, not Matt's token.
2. **GitHub Apps: two, not one.** As first written, one App was to post the gate's check and be
   the agent's identity. That would put the gate's key on the laptop, so any agent could forge a
   passing gate. Matt agreed to split it and registered both himself:
   - **Gate App** `mckruz-review-gate` (App ID 6203872): checks write, pull requests read, no
     webhook, installed on this repository only. Its private key is the secret
     `GATE_APP_PRIVATE_KEY` and its ID the variable `GATE_APP_ID`, both in the GitHub environment
     `crew-gate`, whose deployment-branch policy allows `main` only. The key exists nowhere else.
   - **Agent App** `mckruz-agent` (App ID 6204122): contents, pull requests, issues and workflows
     write; actions, checks and statuses read only; no webhook; installed on this repository only.
     Its key is encrypted on Matt's machine and is never committed. A local helper turns it into
     short-lived installation tokens, so agent sessions push and open PRs as `mckruz-agent[bot]`.
     It cannot write checks or statuses, so it cannot post the gate.
3. **Blocker 2: fingerprint sign-off.** "Must be up to date" stays on.

The options as they were put to him:


1. **Identity.**
   - (a) Keep the agent on Matt's token and make the human-only guard deny sign-off comments,
     `/dismiss` and approvals. This is cheap, but the guard remains a local honour system.
   - (b) Have the agent open PRs and commit as its own bot or App identity, so a real GitHub
     approval from Matt is countable and the agent no longer holds his token. This is stronger, but
     it changes how every agent session pushes.
   - I recommend (b) if the App from decision 2 is created anyway. It is the only option that
     removes the forgery risk rather than guarding it.
2. **Create a GitHub App for the gate.** Without one, the gate guards against honest mistakes
   only, which is the crew's own description of its non-App mode.
3. **Blocker 2.** Choose between the fingerprint sign-off (recommended) and turning off "must be up
   to date". The second means a PR can merge on checks that ran against an older `main`.

## Order of work, if approved

These are small PRs, matching #987's "Done looks like". Each starts in observe mode: it labels and
reports, but blocks nothing.

1. The tier rules, ported with their tests, posting a label only.
2. The summary comment and `/dismiss`, with `review-parsers.mjs` and the telemetry in the same PR.
3. The gate workflow in observe mode: it runs from `main` via `workflow_run` and posts a neutral
   check as the Gate App. It blocks nothing.
4. The fingerprint sign-off and the approver list.
5. A local helper that mints short-lived Agent App installation tokens, so agent sessions push and
   open PRs as `mckruz-agent[bot]` instead of Matt's login, plus the human-only guard update.
6. The shakedown per RAILS.md (throwaway tier 0, 1 and 2 PRs, and the breaker), then enforce mode
   and the ruleset change, with the required check's source pinned to the Gate App. This step
   needs Matt's explicit yes.

## How the gate decides (fixed before step 3 was built)

The gate posts one check run, `review-gate`, as the Gate App, on the PR's head commit. It does so
every time a review finishes and whenever someone comments `/dismiss`, `/signoff` or `/gate` (which
only recomputes). Whether it is in observe or enforce mode is a constant in `main`'s copy of the
workflow, not a repository variable. Matt's token can set variables, so an agent could otherwise
switch the gate back to observe, and a `neutral` check counts as passing a required check.

**The pass rule.** "Effective tier" is the PR's tier, except that tier 0 counts as tier 1 while a
breaker is open.

| Effective tier | Both reviews finished at this head | An open `important` finding | Sign-off for the current fingerprint (step 4) | Enforce mode posts |
| --- | --- | --- | --- | --- |
| any | no | — | — | `failure`: waiting for the review that has not finished |
| any | yes | yes | — | `failure`: names the open findings |
| 0 or 1 | yes | no | not needed | `success` |
| 2 | yes | no | yes | `success` |
| 2 | yes | no | no, or for an older fingerprint | `failure`: sign-off needed, with the fingerprint to sign |

- In observe mode the check is always `neutral`, and its title says what enforce mode would post.
  Enforce mode never posts `neutral` or `skipped`, because both count as passing.
- "Finished" means a completed run of that review for this head commit. The reviews' own required
  checks still decide whether each review passed; the gate adds what they cannot see. A finding
  from an earlier push stays open until a later review names its fix or a human dismisses it.
- **The breaker** is an open issue labelled `rails:breaker`. While one is open, tier 0 counts as
  tier 1: the check says the agent may not merge it on its own. Opening or closing a breaker
  re-runs the gate on every open PR, so a PR that was already green is re-published (#987).

**Where its memory lives.** The gate remembers the PR's highest tier so far (the floor) and the
named findings. It keeps them inside its own check runs' output, and reads them back from the
Gate App's check runs on every commit the PR has had. Those commits are the PR's current commits
plus the commit before each force push, taken from GitHub's force-push events, so a force push
cannot erase the floor.
- Only the Gate App can create or edit its check runs. The REST API offers no way to delete one
  (**Documented**: GitHub's check-runs endpoints are create, get, update, list, annotations and
  re-request).
- The API's `app_id` and `check_name` filters return only that App's runs (**Verified**,
  2026-12-14: `app_id=15368&check_name=grader` returned exactly the Actions grader run; a wrong
  `app_id` returned none).
- An artifact was rejected as the store, because any token with `actions: write` can delete it,
  and that includes Matt's.
- The summary comment keeps a copy of the findings, only so the reviewers' prompts can list them.
  The gate never reads that copy.

[crew]: https://github.com/anthropics/claude-quickstarts/tree/e8af19b80b483eb805b54e1559a3498a32006535/pr-review-crew
