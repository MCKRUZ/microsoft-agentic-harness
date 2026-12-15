#!/usr/bin/env pwsh
#
# human-only-guard.ps1 — keep the agent's hands off the decisions only Matt may make.
#
# The rails promise that "an agent's approval never counts as a human's" (Anthropic, "How the
# Claude Code team does code review"; .github/RAILS.md "Review conventions"). On this solo repo
# that promise is hard to keep mechanically: the agent's `gh` is authenticated AS Matt, so to
# GitHub an agent-applied override label or an agent-posted check result is indistinguishable from
# his. This hook makes the difference real for every action taken through Claude Code. It fires on
# PreToolUse for Bash, PowerShell and the GitHub MCP tools and denies:
#
#   1. Applying an `accepted-risk:*` label. Those labels override a blocking correctness or
#      security finding; accepting a known risk is a human decision.
#   2. Posting a commit status or check run by hand. Required checks are published by the
#      workflows; one posted with Matt's token would stand in for a rail that never ran.
#   3. Posting a `/dismiss F<n>` comment, or writing to the Review Gate's summary comment. A
#      dismissal closes a review finding without a fix (#987 step 2); deciding a finding does not
#      matter is a human call. The Review Gate refuses bot authors itself, but while the agent's `gh`
#      is Matt's login only this hook tells the two apart. Comment text sent through a file
#      (`--body-file`, `--input`, `-F body=@file`) is read too.
#   4. Posting a `/signoff` comment (#987 step 4). A sign-off is Matt's approval of a tier-2 change;
#      any comment text naming the command is denied, well formed or not.
#   5. Changing a repository or environment variable, or an environment. They decide who may sign off
#      or dismiss (`RAILS_SIGNOFF_APPROVERS`, `RAILS_OVERRIDE_APPROVERS`) and which branches may use
#      the Gate App's key (the `crew-gate` environment). Reading them stays allowed.
#   6. Reviewing a PR: approving, requesting changes or commenting as a review, by `gh pr review`, the
#      reviews endpoint, the GraphQL review mutations or the MCP review tools (#987 step 5). Once the
#      agent opens PRs as its own App, an approval sent with the owner's login would count as his.
#   7. With the agent identity on in the clone, `gh`, `git push` and commit-making git commands from the PowerShell
#      tool, which does not get that identity (#987 step 5). The Bash tool runs them as the agent.
#
# The rule still to come (the tier-0 merge rule) ships with the gate step that needs it.
#
# Residual risk, stated plainly (do not describe this hook as stronger than it is): it inspects
# the tool call's own text. An agent determined to evade it could still build the request some
# other way (a script it writes and runs, an encoded body). Matt acting from his own terminal is
# not gated at all — nor should it be. What it does guarantee is that the ordinary paths an agent
# uses cannot make these decisions by accident or by habit.
#
# Contract: emit a PreToolUse hookSpecificOutput with permissionDecision "deny" to block; emit
# nothing (exit 0) to allow. Tests: .claude/hooks/tests/human-only-guard.tests.ps1

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

function Allow { exit 0 }
function Deny([string]$reason) {
  @{
    hookSpecificOutput = @{
      hookEventName            = 'PreToolUse'
      permissionDecision       = 'deny'
      permissionDecisionReason = "human-only-guard: $reason"
    }
  } | ConvertTo-Json -Compress -Depth 5
  exit 0
}

$GitHubWriteVerb = '(?i)(\bgh\b|\bcurl\b|\bwget\b|Invoke-RestMethod|Invoke-WebRequest|\birm\b|\biwr\b|api\.github\.com)'
$DismissPattern = '(?i)/dismiss\s+F\d'
$SignoffPattern = '(?i)/signoff\b'
$SignoffMessage = 'a /signoff comment is Matt''s approval of a tier-2 change. Tell him the PR is ready and show him the fingerprint the gate printed; he posts it.'
# Fail closed, as for comments: any command that names `gh variable` or a variables or environments
# endpoint is denied, unless it is one plain read on one line: `gh variable list|get`, or `gh api`
# whose every flag is on a short read-only list. Telling a write by its flags missed
# `curl --request DELETE`, `-d@file`, quoted PowerShell methods, and bundled or quoted short flags
# (`-iXPATCH`, `'-XDELETE'`), so `gh api` flags are allowed by name, never denied by name. The shell
# can also build a flag the text does not show (`\-XDELETE`, `{-X,DELETE}`), so a read may contain only
# plain characters: no backslash, brace, bracket, glob or history character. GitHub's GraphQL
# environment mutations name no path, so they are matched by name. Reads through curl or PowerShell,
# reads with a jq filter that needs `[` or `|`, and any command whose text merely mentions these words
# (a commit message, a search) are denied too: the accepted cost.
$ConfigTouch = '(?i)(/(variables|environments)\b|\bgh\s+variable\b|\b(create|update|delete)Environment\b)'
$PlainChars = '[A-Za-z0-9 \t_./:=@,''"-]*\z'
$PlainApiRead = '(?i)\A[ \t]*gh[ \t]+api\b' + $PlainChars
$PlainVariableRead = '(?i)\A[ \t]*gh[ \t]+variable[ \t]+(list|get)\b' + $PlainChars
$ApiReadFlags = @('--jq', '-q', '--paginate', '--slurp', '--silent')
# Approving or reviewing a PR, by any route the text can name (fail closed, like the rules above):
# `gh pr review` with flags between the two words (`gh pr -R o/r review`, `--repo=o/r`), the reviews
# endpoint, and the GraphQL mutations. It is matched against the command with its line continuations
# joined (`\` in Bash, a backtick in PowerShell) plus the text of any file the command sends.
$ReviewTouch = '(?i)(\bpr\s+(?:-{1,2}[^\s=]+(?:(?:=|\s+)(?!-)\S+)?\s+)*["'']?review\b|/reviews\b|\b(addPullRequestReview|submitPullRequestReview)\b)'
$ReviewMessage = 'reviewing or approving a PR is Matt''s call: an approval sent with his login counts as his. Tell him the PR is ready instead.'

# One plain `gh api` read: plain characters only, and every token that starts with a dash, wherever a
# quote or `=` puts it, is a read-only flag.
function Test-PlainApiRead([string]$command) {
  if ($command -notmatch $PlainApiRead) { return $false }
  foreach ($m in [regex]::Matches($command, '(?:^|[\s''"=])(-[^\s''"=]*)')) {
    if ($ApiReadFlags -notcontains $m.Groups[1].Value.ToLowerInvariant()) { return $false }
  }
  return $true
}
function Test-PlainConfigRead([string]$command) { return ($command -match $PlainVariableRead) -or (Test-PlainApiRead $command) }
$ConfigMessage = 'repository and environment variables, and environments, decide who may sign off or dismiss and which branches may use the Gate App''s key. Changing them is Matt''s call; tell him what you would change and why.'
$SummaryMarker = 'rail:review-summary'
# Fail closed (Matt's call, 2026-12-13, after the third review round): any command that touches a
# comments endpoint (or `gh pr|issue comment`, or the GraphQL comment mutations) and whose text names
# a finding to dismiss or the summary's marker is denied, whatever tool or flags it uses. Telling a
# read from a write by its flags missed `wget --post-data` and abbreviated PowerShell parameters. The
# one exception is a plain `gh pr view` / `gh issue view`, which cannot write. Some harmless reads
# that name the marker are denied too; that is the accepted cost. The hard stop arrives with the
# agent's own identity (#987 step 5): the Review Gate already refuses any dismissal posted by a bot.
$CommentCommand = '(?i)\bgh\s+(pr|issue)\s+comment\b'
$CommentEndpoint = '(?i)(/comments\b|addComment|updateIssueComment)'
# One command on one line: no chaining, substitution, redirection or line break may follow.
$PlainView = '(?i)\A[ \t]*gh[ \t]+(pr|issue)[ \t]+view\b[^;&|`$<>\r\n]*\z'
$DismissMessage = 'a /dismiss comment closes a review finding without a fix. Deciding a finding does not matter is Matt''s call; tell him which finding and why, and let him post it.'
$SummaryMessage = 'the review summary comment is written only by the Review Gate workflow. Do not edit it or post a copy.'

$RedirectSource = '(?<![<\d])<(?![<(])\s*("([^"]+)"|''([^'']+)''|([^\s;|&)]+))'
function Resolve-CommandPath([string]$path, [string]$baseDir) {
  # Git Bash spells C:\x as /c/x and the user's temp folder as /tmp; `~` is the home folder; a relative
  # path is relative to the session's folder, not this hook's.
  if ($path -match '^/([A-Za-z])/(.*)$') { return "$($Matches[1]):/$($Matches[2])" }
  if ($path -match '^/tmp(?:/(.*))?$') { return Join-Path ([IO.Path]::GetTempPath()) $Matches[1] }
  if ($path -match '^~(?:[/\\](.*))?$') { return Join-Path $HOME $Matches[1] }
  if ($baseDir -and -not [IO.Path]::IsPathRooted($path)) { return Join-Path $baseDir $path }
  return $path
}
# The request text comes from stdin (`@-`, `--input -`, `--body-file -`, quoted or not) and nothing the
# hook can read feeds it. Fail closed: any `|` before the stdin flag means a pipe may feed it, whatever
# else the command holds; otherwise only a heredoc (its text is in the command) or a `<` file that
# exists counts as read (not a pipe, and not a stray `<` inside a jq filter).
function Test-UnreadStdin([string]$command, [string]$baseDir) {
  $stdin = [regex]::Match($command, '(=@-|(--input|--body-file)(\s+|=)["'']?-)["'']?(\s|$)')
  if (-not $stdin.Success) { return $false }
  if ($command.Substring(0, $stdin.Index) -match '\|') { return $true }
  if ($command -match '<<') { return $false }
  foreach ($m in [regex]::Matches($command, $RedirectSource)) {
    $p = @($m.Groups[2].Value, $m.Groups[3].Value, $m.Groups[4].Value | Where-Object { $_ })[0]
    if ($p -and (Test-Path -LiteralPath (Resolve-CommandPath $p $baseDir) -PathType Leaf)) { return $false }
  }
  return $true
}

function Get-ReferencedFileText([string]$command, [string]$baseDir) {
  # Comment text that reaches GitHub through a file rather than the command line.
  $paths = [System.Collections.Generic.List[string]]::new()
  # --body-file / --input (space or =), and gh pr|issue comment's short -F <file>; not gh api's -F key=value.
  foreach ($m in [regex]::Matches($command, '(?:--body-file|--input)(?:\s+|=)("([^"]+)"|''([^'']+)''|(\S+))')) {
    $paths.Add(@($m.Groups[2].Value, $m.Groups[3].Value, $m.Groups[4].Value | Where-Object { $_ })[0])
  }
  foreach ($m in [regex]::Matches($command, '\s-F\s+(?![\w-]+=)("([^"]+)"|''([^'']+)''|(\S+))')) {
    $paths.Add(@($m.Groups[2].Value, $m.Groups[3].Value, $m.Groups[4].Value | Where-Object { $_ })[0])
  }
  # gh api -F key=@file, in every spelling pflag accepts: `-F k=@f`, `-Fk=@f`, `--field k=@f`, `--field=k=@f`.
  foreach ($m in [regex]::Matches($command, '(?:-F|--field)(?:\s+|=)?["'']?\w+=@(?:"([^"]+)"|''([^'']+)''|([^\s"'']+))')) {
    $paths.Add(@($m.Groups[1].Value, $m.Groups[2].Value, $m.Groups[3].Value | Where-Object { $_ })[0])
  }
  # A `<` redirect feeds stdin, which `@-`, `--input -` and `--body-file -` send.
  foreach ($m in [regex]::Matches($command, $RedirectSource)) {
    $paths.Add(@($m.Groups[2].Value, $m.Groups[3].Value, $m.Groups[4].Value | Where-Object { $_ })[0])
  }
  # curl -d / --data* / --json @file, and PowerShell -InFile <file>.
  foreach ($m in [regex]::Matches($command, '(?:\s-d|--data(?:-\w+)?|--json)\s+["'']?@("([^"]+)"|''([^'']+)''|([^\s"'']+))')) {
    $paths.Add(@($m.Groups[2].Value, $m.Groups[3].Value, $m.Groups[4].Value | Where-Object { $_ })[0])
  }
  foreach ($m in [regex]::Matches($command, '-InFile\s+("([^"]+)"|''([^'']+)''|(\S+))')) {
    $paths.Add(@($m.Groups[2].Value, $m.Groups[3].Value, $m.Groups[4].Value | Where-Object { $_ })[0])
  }
  $text = ''
  foreach ($raw in $paths) {
    if (-not $raw -or $raw -eq '-') { continue }
    $p = Resolve-CommandPath $raw $baseDir
    if (Test-Path -LiteralPath $p -PathType Leaf) {
      $text += "`n" + (Get-Content -LiteralPath $p -Raw -ErrorAction SilentlyContinue)
    }
  }
  return $text
}
$OverrideMessage = 'applying an accepted-risk:* label overrides a blocking review finding. Accepting a known risk is Matt''s decision; surface the finding to him instead.'

# With the agent identity on (rails.agentApp.id in the clone's git config), only Bash commands get it:
# Claude Code runs session-start.sh's environment file before Bash commands, never PowerShell ones. So a
# PowerShell `gh` would act with the owner's login and a PowerShell commit would be authored as him.
# Both are denied there, and so is `git push` (whether it reaches the agent's credential helper depends
# on CLAUDECODE reaching PowerShell's child processes, which nothing here checks), fail closed on the words; the same command works from the Bash tool.
# git by name or full path (`& 'C:\...\git.exe' commit`); `.git/COMMIT_EDITMSG` is not git. The scan
# stops only at `;`, `|` or a line break, so a quoted `&` cannot end it early.
$IdentityCommand = '(?i)((?<![\w.-])gh(\.exe)?(?![\w.-])|(?<![\w.-])git(\.exe)?[''"]?\s[^;|\r\n]*\b(commit|merge|rebase|cherry-pick|revert|am|pull|push|tag|notes|stash)\b)'
$IdentityMessage = 'the agent identity is on in this clone, and PowerShell commands do not get it: gh or a push here could act as Matt and a commit would be authored as him. Run this command with the Bash tool instead.'
function Test-AgentIdentityOn([string]$cwd) {
  $gitArgs = @('config', '--get', 'rails.agentApp.id')
  if ($cwd -and (Test-Path -LiteralPath $cwd -PathType Container)) { $gitArgs = @('-C', $cwd) + $gitArgs }
  $null = git @gitArgs 2>$null
  return $LASTEXITCODE -eq 0
}

try {
  $payload = [Console]::In.ReadToEnd() | ConvertFrom-Json
} catch {
  Allow  # not a payload we understand; the other gates still apply
}
$tool = [string]$payload.tool_name
$toolInput = $payload.tool_input

if ($tool -eq 'Bash' -or $tool -eq 'PowerShell') {
  $cwd = [string]$payload.cwd
  # Join line continuations once, before every rule, so a command split across lines reads as the one
  # command the shell runs. Only the running shell's own: in Bash a trailing backtick opens a command
  # substitution and in PowerShell a trailing `\` is a literal, so joining those would hide a second
  # command from the plain-read checks.
  $command = [string]$toolInput.command
  $command = if ($tool -eq 'Bash') { $command -replace '\\\r?\n', ' ' } else { $command -replace '`\r?\n', ' ' }
  if ($tool -eq 'PowerShell' -and $command -match $IdentityCommand -and (Test-AgentIdentityOn $cwd)) {
    Deny $IdentityMessage
  }
  if (-not $command -or $command -notmatch $GitHubWriteVerb) { Allow }

  if ($command -match '(?i)accepted-risk:' -and $command -match '(?i)(--add-label|/labels\b|label(s)?\s*=)' -and $command -notmatch '(?i)\bgh\s+label\s+(create|list|view|edit)\b') {
    Deny $OverrideMessage
  }
  if ($command -match $ConfigTouch -and -not (Test-PlainConfigRead $command)) { Deny $ConfigMessage }
  $reviewText = $command + (Get-ReferencedFileText $command $cwd)
  if ($reviewText -match $ReviewTouch -and -not (Test-PlainApiRead $command)) { Deny $ReviewMessage }
  if ($command -match '(?i)\bgraphql\b' -and (Test-UnreadStdin $command $cwd)) {
    Deny 'a GraphQL request whose text comes through a pipe cannot be checked for a PR review. Write it to a file and send it with -F query=@<file>.'
  }
  if ($command -match '(?i)/(statuses|check-runs)\b' -and $command -match '(?i)(-X\s*POST|--method\s+POST|\s-f\s|\s-F\s|--field|--raw-field|--input)') {
    Deny 'posting a commit status or check run by hand would stand in for a rail that never ran. Only the workflows publish those.'
  }
  if (($command -match $CommentCommand -or $command -match $CommentEndpoint) -and $command -notmatch $PlainView) {
    if (Test-UnreadStdin $command $cwd) {
      Deny 'comment text sent through a pipe cannot be checked. Write it to a file and send it with --body-file <file>.'
    }
    $text = $command + (Get-ReferencedFileText $command $cwd)
    if ($text -match $DismissPattern) { Deny $DismissMessage }
    if ($text -match $SignoffPattern) { Deny $SignoffMessage }
    if ($text -match $SummaryMarker) { Deny $SummaryMessage }
  }
  Allow
}

if ($tool -like 'mcp__github__*') {
  # Every review-writing tool; reading a PR's reviews (pull_request_read) stays allowed.
  if ($tool -match '(?i)review' -and $tool -notmatch '(?i)(_read$|^mcp__github__(get|list|search)_)') { Deny $ReviewMessage }
  $text = $toolInput | ConvertTo-Json -Depth 10 -Compress
  if ($text -match '(?i)accepted-risk:' -and $text -match '(?i)"labels"') { Deny $OverrideMessage }
  if ($tool -match '(?i)comment') {
    if ($text -match $DismissPattern) { Deny $DismissMessage }
    if ($text -match $SignoffPattern) { Deny $SignoffMessage }
    if ($text -match $SummaryMarker) { Deny $SummaryMessage }
  }
  Allow
}

Allow
