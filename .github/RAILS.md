# The delivery rails

This repo's CI/CD + DevOps governance, built to the **Intent Driven Development**
delivery standard. The spec is `delivery-standard/docs/the-rails.md`; the one rule
everything hangs off is **the agent proposes, a gate disposes**.

This page is the operator's guide: what the gates are, what you must do to take
them live, and how to prove they actually catch things.

## The gates

| Gate | File | Fires on | Blocks or advises |
| --- | --- | --- | --- |
| **build-and-test** | `workflows/ci.yml` | every PR | **Blocks** (hard gate) |
| **OWASP Agentic Top-10 Gate** | `workflows/ci.yml` | every PR | **Blocks** (hard gate) |
| **security-review** | `workflows/security-review.yml` | every PR; reviews when the diff contains security-relevant code, touches a gated path, or carries `risk:high` | **Blocks on HIGH** |
| **correctness-review** | `workflows/correctness-review.yml` | every PR; reviews when the diff touches `src/**` | **Blocks on a high-confidence defect** |
| **grader** | `workflows/grader.yml` | every PR | Advisory comment |
| **frontend (Presentation.Dashboard, Presentation.WebUI)** | `workflows/ci.yml` | every PR (no path filter) | **Blocks** — both jobs are required checks (live since before 2026-10-27; the committed ruleset JSON caught up that day) |
| **Documentation Structure Check** | `workflows/docs-links.yml` | PRs and pushes to main touching `documentation/**` | Fails the run on a dead link, stale anchor or sidebar drift; not required |
| **Dependency Audit** | `workflows/dependency-audit.yml` | PRs and pushes to main touching package manifests, plus a schedule | Fails the run on a vulnerable dependency outside the allowlist; not required |
| **docs-drift** | `workflows/docs-drift-check.yml` | pushes to main touching `src/**`, `.github/workflows/**`, `.github/*.md` or `.github/rulesets/**`; manual runs | Opens one doc-fix PR when it finds drift, otherwise writes a "no drift" note to the job summary; not required |
| **AgentHub container build** | `workflows/agenthub-container.yml` | PRs touching `src/`, `skills/`, `agents/`; nightly | Advisory (not required). PRs build amd64 only unless the Dockerfile changes; nightly builds arm64 too |
| **Stop gate** | `../.claude/hooks/stop-build-gate.ps1` | agent tries to finish locally | **Blocks** a red build |
| **Human-only guard** | `../.claude/hooks/human-only-guard.ps1` | every agent Bash, PowerShell or GitHub-MCP call | **Denies** the agent applying an `accepted-risk:*` label, posting a commit status / check run by hand, posting a `/dismiss F<n>` or `/signoff` comment, writing to the review summary comment (comment text sent through a file is read too), changing a repository or environment variable or an environment (they set the approvers and which branches may use the Gate App's key), or reviewing or approving a PR (`gh pr review` with any flags, the reviews endpoint, the GraphQL mutations, by command line, line continuation or file). With the agent identity on, it also denies `gh`, `git push` and commit-making git commands from the PowerShell tool, which does not get that identity. A GraphQL request fed through a pipe is denied, because its text cannot be read. (The tier-0 merge rule arrives with a later gate step.) |
| **Agent identity** | `../.claude/hooks/agent-identity/` | every Claude Code session in a clone where `configure.ps1` was run (it does nothing in a fresh clone) | The agent pushes, commits and uses `gh` as its own GitHub App (`<app>[bot]`), with a short-lived token minted per use from a DPAPI-encrypted key, so its PRs are not the owner's and the owner's approval and sign-off are his alone. Git's credential helper hands every request outside Claude Code to the owner's credential manager, unchanged, and never stores the App's token; git runs a copy installed in the clone's `.git` folder, never the working tree's, so a checked-out branch cannot change what the owner's push runs. Claude Code does not run the session file for PowerShell commands, so `gh`, commits and pushes there could act as the owner: the human-only guard denies them and points to Bash. The five AI rails name the bot in `allowed_bots`, which the review action needs before it runs for any bot |
| **Hook tests** | `workflows/hook-tests.yml` | PRs touching `.claude/hooks/**` or `.claude/settings.json` | Fails the run when any `.claude/hooks/tests/*.tests.ps1` suite fails; not required |
| **Reviewer Eval** | `workflows/reviewer-eval.yml` | PRs touching `.github/*-rubric.md`, `workflows/correctness-review.yml`, `workflows/security-review.yml`, `.github/reviewer-eval/**` or the workflow itself; weekly (Mondays); manual runs | Replays historical cases through the correctness reviewer and scores them in the job summary; on a PR it fails the run if recall drops below the last scheduled run's; not required |
| **Security Gate Vocabulary Check** | `workflows/security-gate-vocabulary-check.yml` | monthly (the 1st); manual runs; never on PRs | Replays `.github/scripts/security-gate-scope.test.sh` against fixed historical PRs; a failure means the gate's vocabulary needs attention, not that a PR did something wrong; not required |
| **Review Gate** | `workflows/review-gate.yml` | when Correctness Review or Security Review finishes on a PR (`workflow_run`), on a `/dismiss`, `/signoff` or `/gate` PR comment (`issue_comment`), and on every open PR when a `rails:breaker` issue opens, closes or is relabelled (`issues`); all run `main`'s copy | Labels each PR `tier:0`, `tier:1` or `tier:2` from its changed paths (`scripts/tier-rules.mjs`), keeps one review summary comment per PR in which findings have stable names and humans dismiss them (`scripts/review-summary.mjs`), and posts the `review-gate` check **as the Gate App** by the pass rule (`scripts/review-gate.mjs`). **Enforce mode** (the `MODE` constant in the workflow): the check is `success` or `failure` by the pass rule, and the `main-branch-protection` ruleset requires it with its source pinned to the Gate App (App ID 6203872), so a `review-gate` check from any other source does not count. The owner's admin pull-request bypass still applies. Built in #987 (`documentation/design/987-review-gate-proposal.md`) |
| **Rails Telemetry** | `workflows/rails-telemetry.yml` | weekly (Mondays); manual runs; PRs touching `scripts/rails/collect-review-metrics.mjs`, `scripts/rails/lib/**`, `scripts/rails/tests/**` or the workflow itself | Collects review metrics into the job summary and, outside PRs, commits them to the `rails-telemetry` data branch; not required |

> **All five AI rails (security-review, correctness-review, grader, docs-drift, reviewer-eval) run on
> the Claude subscription, not metered API credits.** Every one of
> them passes `claude_code_oauth_token: ${{ secrets.CLAUDE_CODE_OAUTH_TOKEN }}` and **no**
> `anthropic_api_key`. That is the whole reason they can be enabled at all: correctness-review,
> grader and docs-drift were previously disabled at the GitHub level because they billed
> `ANTHROPIC_API_KEY` and re-trigger on every push to a PR branch, so a fix-then-push rhythm paid
> for the Opus correctness reviewer several times per PR. Same reviewers, same rubrics, different
> pot — the one `scripts/rails/run-gates.sh` already used locally.
>
> **Do not add `anthropic_api_key` back as a fallback.** The action forwards both credentials to
> the CLI and does not itself decide precedence, so passing both leaves the billing pot undefined
> and silently reintroduces the metered spend. A missing or rejected token must fail loudly.
>
> `run-gates.sh` is now a genuine pre-flight rather than a substitute: it catches findings before
> a PR cycle, but the remote rails are the enforcement boundary again. Correctness and doc-drift
> coverage is no longer on the honour system.
>
> **security-review and correctness-review are both *required* checks**, so disabling either would
> wedge every PR on a check that never reports. Both run on every PR and decide internally whether
> the expensive reviewer step is warranted — security-review from the diff's content
> (`.github/scripts/security-gate-scope.sh`), correctness-review from whether `src/**` changed.
> Expect both on most source PRs; that is the intended trade, not a misconfiguration.

Branch protection (`rulesets/main-branch-protection.json`) makes the six
blocking checks mandatory and requires a non-author approval + code-owner review.

The agent's `gh` is authenticated as Matt, so to GitHub an agent-made decision looks exactly like
his. The human-only guard is what keeps "an agent's approval never counts as a human's" true for
everything done through Claude Code. Its limits are stated in its header: it reads the tool
call's own text (and a `--body-file`), so a determined workaround is possible, and it does not
gate Matt's own terminal.

### Running the gates locally, before you push

`scripts/rails/run-gates.sh` runs those same gates on your machine — same diff
base, same changed-line anchors, same rubrics, same verdict protocol, same
applicability rules.

```bash
scripts/rails/run-gates.sh --list          # which gates apply to this branch, and why
scripts/rails/run-gates.sh                 # same as --fast (the default)
scripts/rails/run-gates.sh --fast          # compile/test gates only, no AI reviewers
scripts/rails/run-gates.sh --all           # every applicable gate, AI reviewers included
scripts/rails/run-gates.sh --correctness   # one named gate
scripts/rails/run-gates.sh --docs-drift    # advisory: what docs this change staled
```

Note that the reviewers diff **committed** state (`<base>...HEAD`), exactly as CI does.
Running the gate with work still in the working tree reviews the previous commit and will
happily report on code you have already changed — commit first, then run.

**`--fast` is the default (2026-08 change; made the script's actual no-flag default 2026-09-28).** `security-review` and
`correctness-review` are REQUIRED, blocking checks on every PR already — they run
remotely regardless of what happened locally first, so they are the real enforcement
boundary either way. Running the equivalent AI reviewers again locally, ahead of that,
duplicates coverage that's going to happen anyway: it doesn't raise the bar (the remote
gates re-derive their own verdict server-side, unaffected by any local run), and unlike
CI it has no `--max-turns` ceiling, so it can run arbitrarily long — measured once at
2.5+ hours against a mid-size diff, an order of magnitude slower than the CI round trip
it was meant to save. `--fast` (build/test/owasp/docs-links, plain dotnet/node, no local
`claude` subprocess) catches the cheap, obvious failures — won't build, fails a test —
in minutes, without competing with anything else running on the developer's machine
while it runs. `--all` still exists and is still worth it for a diff small enough that
the AI gates finish quickly; it's no longer the default expectation.

It is a pre-flight, **not** a replacement. It runs on a developer's machine with
their credentials, so the remote gates remain the enforcement boundary regardless —
do not disable the workflows on the strength of it. Its deliberate differences from
CI (no PR comment, no turn ceiling, local-only `--accept-risk`) are documented in
the script header.

One more thing is now gated on it running, though not cryptographically verified: a
clean run — `--fast` or the full applicable set, at the default base — writes its own
`run-gates` receipt (`.claude/.review-receipts/<fingerprint>.run-gates`), and
`.claude/hooks/review-gate.ps1` blocks `git push`/`gh pr create` through Claude Code
until that receipt exists for the exact diff being pushed — the same mechanism already
used for the `/code-review` and `/simplify` receipts (see review-cadence.md). Unlike
those two, the run-gates receipt is written by the script itself, not typed from memory,
so the intended path to producing it is an actual passing run. That is a convention this
hook makes the path of least resistance, not a technical guarantee: an agent with shell
access can still call the underlying writer by hand and skip the run entirely, exactly
as it could type a fake `/code-review` summary. What it does achieve is making the
honest path (run the gates, get the receipt for free) easier than the dishonest one,
which stops a fix-then-push rhythm from skipping even the cheap local pre-flight *by
default* and reaching CI with something that was never going to build. It does not, and
can't, guarantee any given fix is actually correct or complete, or that the receipt
wasn't hand-written — that's still on the reviewer (locally, and via `/code-review`/
`/simplify`) and on the remote gates re-deriving their own verdict (the actual
enforcement boundary for correctness and security).

## Go-live — what a human must do (not automatable from here)

These are deliberate, outward-facing actions. Nothing in this PR performs them.

1. **Install the Claude GitHub App** on the repo: run `/install-github-app` in
   Claude Code, or install from <https://github.com/apps/claude>. Needed for the
   grader, security-review, correctness-review, and docs-drift workflows. (Repo admin required.)
2. **Add the `CLAUDE_CODE_OAUTH_TOKEN` repository secret.** Mint it in a real terminal with
   `claude setup-token` (it needs an interactive TTY — running it inside an agent session
   produces no output), then `gh secret set CLAUDE_CODE_OAUTH_TOKEN` and paste at the prompt so
   the value never reaches your shell history. All five AI rails authenticate with this and
   nothing else, so the spend lands on the Claude subscription. Until it is set, the
   security-review and correctness-review gates **fail closed on the PRs they review** (by
   design) and the grader stays green/no-op. `ANTHROPIC_API_KEY` is no longer used by any
   workflow — see the note under the gates table before adding it back.
3. **Apply branch protection** once you've read the desired ruleset:
   ```bash
   scripts/rails/apply-branch-protection.sh --dry-run   # review the plan
   scripts/rails/apply-branch-protection.sh             # apply (prompts to confirm)
   ```
   This is the only sanctioned way to change branch protection — edit the JSON,
   re-run the script. Do not hand-edit rules in the GitHub UI.
4. **~~(Optional) Promote correctness-review to a required check.~~ Done 2026-07-30.**
   `correctness-review` is in the `required_status_checks` array of
   `rulesets/main-branch-protection.json` and live on `main`. A `CORRECTNESS_VERDICT: BLOCK`
   now stops the merge; the audited `accepted-risk:correctness` label is the only override.
   To reverse it, remove the context from the JSON and re-run the apply script — do not
   disable the workflow, which would leave the required check permanently unreported.

## Review conventions (a frozen interface)

Several rails emit text that other rails parse: the grader reads the PR body, the telemetry job
counts rounds and dispositions, the circuit breaker reads tier labels. These strings are an
interface. Change one only together with every reader, in the same PR.

Rows marked **(planned)** belong to the risk-tier system, which is being redesigned: a first version
(PRs #980/#981, closed unmerged on 2026-10-27) hit the three-round review cap. Two blockers were
structural: GitHub's Actions token cannot resolve review threads, so "every thread resolved" would
have meant resolving every finding by hand; and a sign-off bound to the exact head commit is voided
by the update-to-main that strict required checks force. The review summary comment and `/dismiss`
(#987 step 2) replace the planned finding-marker, severity-tag and disposition rows; those rows,
and their parsers, go once the summary has run on a real PR. Nothing writes a planned row yet; the
telemetry collector already parses every one of them (it reports "no data" until they appear), so a
format change must update `scripts/rails/lib/review-parsers.mjs` in the same PR.

| What | Exact form | Written by | Read by |
| --- | --- | --- | --- |
| Risk tier label | exactly one of `tier:0`, `tier:1`, `tier:2` | the Review Gate (`review-gate.yml`), from the PR's changed paths including the old names of renamed files, never the author; a tier never falls across pushes | telemetry |
| PR body sections | `## Intent`, `## Testing evidence`, `## Risk`, `## How to revert`, `## Explainer` | the agent, from `PULL_REQUEST_TEMPLATE.md` | grader (empty Testing evidence or How to revert = `INSUFFICIENT SPEC`), telemetry |
| Local review rounds | a line `Review-rounds: <n>` in the PR body (`<n>` = local `/code-review` rounds before the push; `cap` when the 3-round cap was hit) | `pre-push-review` skill | telemetry |
| Review summary comment | one PR comment by `github-actions[bot]` whose first line is `<!-- rail:review-summary -->`; a copy of the findings (F1, F2, ... and the runs seen) is deflated JSON in `<!-- rail:review-summary-state:<base64> -->` | the Review Gate only; the human-only guard denies the agent editing it | the reviewers (their still-open findings), humans. **The copy is not tamper-proof:** anyone with write access can edit the comment, and so can the PR's own review run (it holds a `github-actions[bot]` token with `pull-requests: write`). So it is re-validated as strictly as model output and only feeds the reviewers' prompts; the gate never reads it |
| Review gate check | a check run named `review-gate` by the Gate App (`mckruz-review-gate`, App ID 6203872) on the PR's head, with `external_id` `pr-<n>`; its output text ends with the gate's memory (the PR number, tier floor, findings, and the last 50 heads whose fingerprint it showed) as deflated JSON in `<!-- rail:review-gate-state:<base64> -->` | the Review Gate only: the App's key is a secret of the `crew-gate` environment, which only `main` may use. Only the App can write its check runs, and the API cannot delete one | the Review Gate (its memory, read back from every commit the PR has had, including the one before each force push, filtered by App ID and PR; if GitHub lists fewer commits than the PR has, the tier is held at 2); humans; the ruleset once enforced (step 6) |
| Findings file | `${RUNNER_TEMP}/<reviewer>-findings.json`: `{"findings":[{"anchor":"<path>:<line>","class":"<kebab-class>","tag":"important\|nit\|pre-existing","title":"..."}],"resolved":[{"id":"F<n>","anchor":"<path>:<line>"}]}`; the shell packages it with the verdict as artifact `review-findings-<reviewer>` | the CI reviewers (rubric, Output item 3) | the Review Gate, which checks each artifact against the run it came from |
| Dismissal | a new PR comment whose first line is `/dismiss F<n> <wrong\|intentional\|didnt-matter> <reason>` | a human with write access, checked when the gate runs; an `important` finding needs an override approver; an edited comment does not count; never an agent | the Review Gate (re-derived from the comments on every run; a comment older than the finding it names does not count, and a dismissed finding never absorbs a new report) |
| Sign-off | a new PR comment whose first line is `/signoff <fingerprint>`, where the fingerprint is the 40-character one the Review Gate shows on a tier-2 PR (`git patch-id --verbatim` of the PR's diff from its merge base; `.github/scripts/fingerprint.sh`) | an approver (`RAILS_SIGNOFF_APPROVERS`, else `RAILS_OVERRIDE_APPROVERS`, else the repository owner) with write access, checked when the gate runs; not a bot; an edited comment does not count; never an agent | the Review Gate: it holds while the fingerprint is unchanged, the head the gate showed it on (the newest one before the comment) is still in the PR's history, and every commit since then is a merge with no conflict resolved, so an update-from-main merge that leaves the PR's changes alone keeps it and any other commit voids it; telemetry (`tier2_signoffs`) |
| Finding marker **(planned)** | hidden `<!-- rail:<reviewer> sha=<head7> anchor=<path>:<line> class=<kebab-class> tag=<important\|nit\|pre-existing> -->` as the first line of each inline review comment; `<reviewer>` is `correctness`, `security` or `deep-review` | the CI reviewers | the next review round (no repeats), telemetry |
| Severity tag **(planned)** | `[Important]`, `[Nit]`, `[Pre-existing]` at the start of the visible comment text | the CI reviewers | humans, telemetry |
| Disposition **(planned)** | a reply on the finding's thread: `Disposition: <fixed\|wrong\|intentional\|didnt-matter> — <reason>`, then the thread is resolved | the agent; `[Important]` may be closed as `wrong`, `intentional` or `didnt-matter` only on Matt's word | telemetry (noise rate) |
| Matt's review time | a PR comment `Reviewed: <n> min` | Matt, when he merges a PR he read | telemetry |
| Override approvers | repository variable `RAILS_OVERRIDE_APPROVERS` (comma-separated logins; default: the repository owner) | the repo admin | `override-applied-by-owner.sh` — an `accepted-risk:*` label counts only if its latest `labeled` event is by an approver |
| Circuit breaker | an **open** issue labelled `rails:breaker` | a human | the Review Gate (while one is open, tier 0 counts as tier 1, so the agent may not merge a PR on its own; opening or closing one re-runs the gate on every open PR), telemetry (`guardrails.open_breakers`) |

Receipt kinds under `.claude/.review-receipts/`: `code-review`, `simplify`, `run-gates`,
`round-cap` (written when the 3-round cap stops the loop; while it exists the push gate denies),
and `round-cap-ack` (Matt's verbatim "push anyway", which releases the cap; the writer refuses an
empty one). `-Round <n>` records which local round a receipt closes. A receipt may carry a findings array, one object per finding:
`{"anchor": "<path>:<line>", "class": "<kebab-class>", "tag": "important|nit|pre-existing", "disposition": "fixed|wrong|intentional|didnt-matter"}`.

## Required status checks

The ruleset requires exactly these check contexts to be green before merge:

- `build-and-test`
- `OWASP Agentic Top-10 Gate`
- `security-review`
- `correctness-review`
- `frontend (Presentation.Dashboard)`
- `frontend (Presentation.WebUI)`

The live ruleset is the authority; `rulesets/main-branch-protection.json` must match it exactly.
On 2026-10-27 it did not (live required the two frontend jobs and
`require_extra_approval_for_unattributed_changes`; the JSON had neither), so re-running the apply
script would have silently dropped two required checks. Check parity before any apply:

```bash
N='{bypass_actors, rules: [.rules[] | {type, parameters: (.parameters // null)}]}'
diff <(jq -S "$N" .github/rulesets/main-branch-protection.json) \
     <(gh api repos/MCKRUZ/microsoft-agentic-harness/rulesets/17747162 | jq -S "$N")
```

A second live ruleset, `Protection` (id 16093641: deletion + non-fast-forward, `include: []`),
targets no branch and therefore does nothing. It is not managed here; it is recorded so nobody
mistakes it for the main-branch protection.

Overrides, both audited on the PR timeline and both Matt's alone (the human-only guard denies the
agent applying them): `accepted-risk:correctness` and `accepted-risk:security` accept a **known**
finding. Neither overrides a review that did not finish (a provisional block).

The grader is intentionally **not** required — it advises the human Checker.

Every required check must **report on every PR**, including ones it has nothing to say about.
That is why none of the three workflows behind the six required checks (`ci.yml`,
`security-review.yml`, `correctness-review.yml`) carries a `paths:` trigger filter: a workflow that does not run
leaves its required context pending forever and the PR cannot be merged at all. Each decides
internally whether to do expensive work and short-circuits to success otherwise. Never "optimise"
one of these by adding a path filter to its trigger.

## Solo-repo accommodation (read this)

GitHub forbids approving your own PR, so on a single-maintainer repo the
"non-author approval" rule cannot be self-satisfied. The ruleset is configured
**armed with an owner bypass**: it requires 1 approval + code-owner review, but
the repository-admin role is a bypass actor with `bypass_mode: pull_request`, so
you can still self-merge your own PRs today. `pull_request` (not `always`) is
deliberate: even the owner cannot push *directly* to `main` skipping CI — every
change to `main` still rides a PR and its checks; the bypass only waives the
human-approval requirement that a solo repo can't satisfy.

This is honest, not hidden: the human-review rule is fully wired and becomes real
the moment a second collaborator (or a review bot) joins — at that point, **remove
the bypass actor** from `main-branch-protection.json` and re-apply. Until then,
treat the bypass as the methodology's deliberately-expensive escape hatch
(the-rails.md §4), not as routine.

## Gate integrity (known residual risk)

These workflows trigger on `pull_request`, which runs the **PR's own copy** of the
workflow, the rubric, and the gated-path regex. For a same-repo branch that runs
with secrets, a PR could in principle weaken its own gate (rewrite the rubric to
force `PASS`, edit the regex to exclude its path, neutralize the enforce step).
Mitigations in place: the verdict file is written/read outside the working tree
and any committed copy is deleted before review (so a planted `PASS` can't pass);
and changes to `.github/**` are themselves a gated path requiring code-owner
review. One workflow is the deliberate exception: `review-gate.yml` runs on
`workflow_run`, `issue_comment` and `issues`, so GitHub always runs `main`'s copy and a PR cannot grade itself;
in exchange it must never check out or run PR code, and it treats the review artifacts it downloads
as untrusted data (its header says how). Its check is posted by the Gate App, whose key only `main`
can reach (the `crew-gate` environment), so no workflow on a branch and no person's token can post
a `review-gate` check that the ruleset, once it pins the check to the App, would accept. The real closure is a **non-author
review of rails changes** — which is
exactly what branch protection enforces once a second reviewer exists (remove the
owner bypass then). **Never** switch these workflows to `pull_request_target`:
that would expose secrets and the write token to forked-PR code.

## Prove the rails (the shakedown — the-rails.md §9)

> A pipeline that has never caught anything is not proven — it is merely present.

Before trusting these, force each one to fail and confirm it's caught:

- **Stop gate** — break a `.cs` file under `src/`, then try to end a Claude Code
  turn. The Stop hook must refuse and hand back the build error.
- **grader** — open a PR whose description claims something the diff does not do.
  The grader's comment must call out the mismatch.
- **security-review** — open a throwaway PR with a planted HIGH issue, either on a
  gated path (a comment in a file under `**/Auth/`) or on the content signal (any
  `src/**` change touching `OwnerId`/`[Authorize]`). The check must go red. Close it
  unmerged. `bash .github/scripts/security-gate-scope.test.sh` verifies the trigger
  itself, by replaying every PR the gate is known to have missed: the six the
  folder-only filter skipped (#203–#210), #215's path confinement, #227's dead
  tool-permission control, and #226's rewrite of the push gate. Each miss was a
  category the trigger had no word for, so a new miss belongs in that suite before
  it is fixed.
- **correctness-review** — open a throwaway PR with a planted high-confidence
  defect under `src/` (e.g. an inverted null check or an off-by-one that drops a
  row). The check must go red with `CORRECTNESS_VERDICT: BLOCK`; then apply the
  `accepted-risk:correctness` label and confirm it goes green. Close it unmerged.
  Do this before promoting it to a required check (go-live step 4).
- **CI / OWASP** — already exercised by every real PR.

## Deferred (not built — no cloud deployment exists yet)

Deploy/promotion pipeline, rollback rehearsal, IaC (Bicep) + its what-if/policy
funnel, production Key Vault secret rotation, and the `specs/` system. Revisit
when the project gains cloud infrastructure (the-rails.md §5–§6, §8).
