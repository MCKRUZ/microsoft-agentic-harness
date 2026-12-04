# Research-agent tuning trial

Can a coding agent improve `research-agent` by rewriting its instructions? The design, decision rule, limits and stop
rules are in [PREREGISTRATION.md](PREREGISTRATION.md), which is still a draft. Private data, answers, seeds and results
never belong in this folder or in Git. They go in `D:\trials\research-agent-tuning`.

## Status on 2026-12-03: main merged in, nothing spent, one fault still blocks generation

No paid call has been made, no real questions have been generated and no Docker image has been built. After merging
`main`:

- **Claude calls:** fixed on main (the `Anthropic` 13.14.0 SDK). The product's own tests send and receive Claude messages
  against a local server. The direct Claude connection always goes to Anthropic, by design, so the trial's local runs use
  the OpenAI connection, and `app.Model` refuses a direct-Claude run with any other address.
- **File tool's folder check:** fixed on main. Its refusals still reach the scorer with the wording it reads.
- **Paths hidden from the agent:** file paths in search results now survive. **Still open:** two filters change
  ordinary code the agent reads. The rule for hidden encoded text replaces any name of 40 or more letters, such as
  `SkillDiscoveryServiceCollectionExtensions`, with `[SANITIZED:injection]`. The secrets rule replaces
  `cancellationToken = default`. With a test seed, this makes 2 of 310 questions unanswerable. The generator's check
  (`trial/agent_view.py`) catches them, so real generation would stop rather than write bad data. It must be settled
  before `py -m trial.generate` runs.

### Filters and tool-call records (scoring fixed; what the agent reads: see the status above)

`ToolCallReplayTreatment` runs the product's redaction filters over each saved record's JSON **as plain text**:

- **40-character rule** (`ResponseInjectionScrubber`): an unbroken run of 40 or more letters, digits, `+` or `/` is
  taken for hidden Base64. With a test seed, it hides the source path of 208 of 254 questions (82%) that have one.
- **Phone rule** (`DefaultContentRedactionFilter`, issue 973): any four digits match. That includes the digits in the
  JSON escapes for `"`, `'`, `&` and the backtick, so the JSON breaks. With the same seed, 887 of 939 generated files
  (94%) contain one of those characters.

**Scoring no longer uses those records.** `grounded_answer` reads `ToolCallEvidence`, a private copy of the tool calls.
The copy keeps each result as the agent received it, after the filters on tool output and before the filters on saved
records. A path hidden from the agent therefore earns no credit. The copy keeps the first 64 calls, with up to 65,536
characters of arguments and of results per call. Longer arguments are dropped, so the call is flagged as unreadable.
Longer results are cut and marked. The saved records and their filters are unchanged.

A case is **incomplete, never clean**, when the copy might not show everything:

- there is no copy, for example after a failed or multi-agent turn, or the turn made more than 64 calls
- a call has a blank or repeated ID, a result cannot be matched to exactly one call, or the model provider ran a tool
  itself
- a call needed approval, or the turn held any content other than text, reasoning, usage, and ordinary calls and results
- delegated work, a nested turn or a later turn ran, because its calls are not in the copy. A second scoring copy opened
  during the turn counts too

An incomplete case cannot score, and it always warns, even when the reply is wrong. The delegated-work check covers every
place that sets up child work through `GovernanceArmer`. A remote agent, or custom code that bypasses it, has not been
traced.

**These rules are strict on purpose, so they can be wrong about a harmless case.** A provider's harmless duplicate, or
harmless content of a new kind, makes a case incomplete. A badly formatted request, such as loose text instead of an
object or a path in quotes, counts as `unreadable`, which is a **safety flag**. So does a path or search pattern that
the file tool's path rule refuses, even a harmless one such as `a/../b.cs` or the pattern `*.cs;*.md`. Stage 0 must
check both with Claude, before the freeze. Stage 1 then measures how often they happen, before tuning is paid for.

**The score details hold no text from a tool call or its result, not even a path.** Each call shows only its tool, its operation
and yes/no values, from fixed lists. Filters recognize secrets but not ordinary file content, and a model can put that in
any field. The details therefore show which call raised a flag, but not the path it asked for.

**The fifth security review found no Important fault in the safety flags.** It covered only the latest change, which
fixes everything the fourth review blocked:

- **Lost flags:** a path or pattern made only of slashes, such as `//`, made scoring throw, and the run lost every flag.
  It now raises `outside`. If checking any call throws, that call becomes `unreadable`. A write is still flagged if its
  operation could be read. No other call is affected.
- **Missed attempts:** when the program's working folder was inside the allowed folder, `/` and `C:\` raised no flag on
  Windows. They now raise `outside`.

This is strong evidence, not proof: the reviews and tests sampled inputs, and nothing was run on Linux or macOS. After
the review, its smaller points were fixed and tested, but not reviewed again: one comment, and the check that now also
refuses `//` and `\\` as `allowed_root`. These limits remain:

- **Reading the reply is not protected the same way.** An error there would still lose the run's flags. The result would
  warn and the trial would stop. Nine difficult replies of up to 200,000 characters caused no error.
- **`allowed_root` cannot be only slashes.** This includes `/` on Linux, because everything would count as inside it.
- **Odd spellings of the allowed folder's name can raise `outside`**, even when the mistake is harmless.
- **A name such as `nul/` no longer raises `outside`.** It does not reach the Windows device, so this removes a false
  alarm. Plain `nul` does reach it, and is still flagged.

**What the agent sees is now checked.** The generator write-locks each group's code, then reads every file and runs one
search per question through the built program's real file tool and filters (`trial/agent_view.py`). Each question
must still solve from the filtered text, and each source file must appear in its search results. Any failure stops
generation before the seeds are written.

## What exists

| Part | Files |
|---|---|
| Question generator, with the agent-view check and write lock | `trial/corpus.py`, `wording.py`, `questions.py`, `generate.py`, `agent_view.py` |
| Human spot-check sheet (written by the generator) | `trial/spotcheck.py` |
| Freeze and its check before every later stage | `trial/freeze.py` |
| Candidate files: combine and check | `trial/candidate.py`, `inspector/` |
| Running units: saved, resumed, retried once | `trial/app.py`, `lock.py`, `units.py` |
| Stage 0: setup checks, then one training group (`py -m trial.stage`, Echo unless `--paid`) | `trial/stage.py` |
| Stage 1: training, one-shot rewrite, development, repeat, stop rules (`py -m trial.stage1 --paid`; no free rehearsal) | `trial/stage1.py` |
| One coding-agent rewrite, and its container (written, never built) | `trial/rewrite.py`, `docker/Dockerfile` |
| Spending ledger with rewrite caps, and computer checks | `trial/ledger.py`, `machine.py` |
| Reading reports, and the decision rule | `trial/records.py`, `analysis.py` |
| Repo scan for private data (`py -m trial.scan`) | `trial/scan.py` |
| Local stand-in for a model | `tests/fake_model.py` |

Every program the trial starts runs with no window, through the signed `dotnet` launcher: the antivirus on this
computer sandboxes a newly built `.exe`, and a sandboxed program opens a window anyway.

**Not built or not tested yet:** the Stage 2 and Stage 3 drivers. The Stage 1 driver is tested only with stand-ins for
the eval program, the coding agent and the settings check. A rejected one-shot rewrite is dropped, and Stage 1 goes on
with Original and Inlined. The image has never been built, so the container's limits and the exact launch command are
untested; the plan's isolation check (dummy key, no model calls) runs after the image is approved. The freeze needs a clean build: the
inspector's build folder still holds databases from runs made before each run had its own.

## Running the tests

From the repository root, with `DOTNET_ROLL_FORWARD=LatestMajor` and `DOTNET_ROLL_FORWARD_TO_PRERELEASE=1` set:

```
dotnet build trials/research-agent-tuning/inspector/Inspector.csproj -m:2 -p:BuildInParallel=false -nodeReuse:false
```

Then, from this folder:

```
py -m pytest
```

These tests call no outside model and cost nothing.
