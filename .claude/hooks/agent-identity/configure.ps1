#!/usr/bin/env pwsh
#
# configure.ps1: turn the agent identity (#987 step 5) on or off for this clone. Run it by hand,
# from the clone, once. Everything it writes is this clone's local git config, shared by all of its
# worktrees and never committed.
#
#   pwsh -File .claude/hooks/agent-identity/configure.ps1 -AppId <id> -KeyFile <path to DPAPI key>
#   pwsh -File .claude/hooks/agent-identity/configure.ps1 -Remove
#
# On: it checks the App with agent-token.ps1 -Mode verify, looks up the App's bot user, and records
# rails.agentApp.{id,keyFile,login,userId}. It then makes git-credential-agent.sh the ONLY
# credential helper for github.com in this clone: git sends `store` to every helper on the list, so a
# second helper would save the agent's token as the owner's login. Outside Claude Code the helper
# passes every request to `git credential-manager`, so the owner's pushes behave as before. A
# worktree whose branch predates the helper falls back to the credential manager too.
# The SessionStart hook (session-start.sh, wired in .claude/settings.json) reads the same config.
[CmdletBinding(DefaultParameterSetName = 'On')]
param(
  [Parameter(Mandatory, ParameterSetName = 'On')][ValidatePattern('^\d+$')][string]$AppId,
  [Parameter(Mandatory, ParameterSetName = 'On')][string]$KeyFile,
  [Parameter(Mandatory, ParameterSetName = 'Off')][switch]$Remove
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$HelperKey = 'credential.https://github.com.helper'
# Found from the worktree git runs in, so a branch without this script keeps the credential manager.
$Helper = '!f() { s="$(git rev-parse --show-toplevel 2>/dev/null)/.claude/hooks/agent-identity/git-credential-agent.sh"; if [ -f "$s" ]; then sh "$s" "$@"; else git credential-manager "$@"; fi; }; f'

function Clear-AgentConfig {
  foreach ($key in 'rails.agentApp.id', 'rails.agentApp.keyFile', 'rails.agentApp.login', 'rails.agentApp.userId', $HelperKey) {
    git config --local --unset-all $key 2>$null
    if ($LASTEXITCODE -notin 0, 5) { throw "could not remove $key" }  # 5: it was not set
  }
  $global:LASTEXITCODE = 0
}

if ($Remove) {
  $PSNativeCommandUseErrorActionPreference = $false
  Clear-AgentConfig
  Write-Host 'Agent identity removed from this clone; git and gh use your own login again (new sessions).'
  exit 0
}

if (-not (Test-Path -LiteralPath $KeyFile -PathType Leaf)) { throw "No key file at $KeyFile." }
git config --local rails.agentApp.id $AppId
git config --local rails.agentApp.keyFile (Resolve-Path -LiteralPath $KeyFile).Path

$verify = pwsh -NoProfile -NonInteractive -File (Join-Path $PSScriptRoot 'agent-token.ps1') -Mode verify | ConvertFrom-Json
if ($verify.app -notmatch '^([A-Za-z0-9-]+) \(ID (\d+)\)$' -or $Matches[2] -ne $AppId) { throw 'The key does not belong to that App.' }
$login = "$($Matches[1])[bot]"
$userId = (Invoke-RestMethod -Uri "https://api.github.com/users/$([uri]::EscapeDataString($login))").id
git config --local rails.agentApp.login $login
git config --local rails.agentApp.userId $userId

$PSNativeCommandUseErrorActionPreference = $false
git config --local --unset-all $HelperKey 2>$null
$PSNativeCommandUseErrorActionPreference = $true
git config --local --add $HelperKey ''
git config --local --add $HelperKey $Helper
Write-Host "Agent identity on for this clone: $login (user $userId). New Claude Code sessions push, commit and use gh as it."
Write-Host "Token can: $($verify.token_permissions)"
