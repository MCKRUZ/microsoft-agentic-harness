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
# passes every request to `git credential-manager`, so the owner's pushes behave as before.
#
# git runs a COPY of the helper and agent-token.ps1, installed in <git common dir>/agent-identity/,
# never the files in the working tree: otherwise checking out a branch that changed them (an outside
# contributor's PR, say) would run that branch's code on the owner's next push, with the owner's
# credential manager in reach. This guards against a checked-out branch only: anything that can write
# the clone's .git folder can still change the copy. Re-run this script to install a changed helper.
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
$Installed = Join-Path ((Resolve-Path -LiteralPath (git rev-parse --git-common-dir)).Path) 'agent-identity'

function Clear-AgentConfig {
  foreach ($key in 'rails.agentApp.id', 'rails.agentApp.keyFile', 'rails.agentApp.login', 'rails.agentApp.userId', $HelperKey) {
    git config --local --unset-all $key 2>$null
    if ($LASTEXITCODE -notin 0, 5) { throw "could not remove $key" }  # 5: it was not set
  }
  $global:LASTEXITCODE = 0
  if (Test-Path -LiteralPath $Installed) { Remove-Item -LiteralPath $Installed -Recurse }
}

if ($Remove) {
  $PSNativeCommandUseErrorActionPreference = $false
  Clear-AgentConfig
  Write-Host 'Agent identity removed from this clone; git and gh use your own login again (new sessions).'
  exit 0
}

if (-not (Test-Path -LiteralPath $KeyFile -PathType Leaf)) { throw "No key file at $KeyFile." }
$keyPath = (Resolve-Path -LiteralPath $KeyFile).Path

# Verify before writing anything, with the settings passed for this one run only; any GIT_CONFIG_*
# the caller had set is put back afterwards.
$passed = [ordered]@{
  GIT_CONFIG_COUNT = '2'
  GIT_CONFIG_KEY_0 = 'rails.agentApp.id'; GIT_CONFIG_VALUE_0 = $AppId
  GIT_CONFIG_KEY_1 = 'rails.agentApp.keyFile'; GIT_CONFIG_VALUE_1 = $keyPath
}
$saved = @{}
foreach ($name in $passed.Keys) {
  $saved[$name] = [Environment]::GetEnvironmentVariable($name)
  [Environment]::SetEnvironmentVariable($name, $passed[$name])
}
try {
  $verify = pwsh -NoProfile -NonInteractive -File (Join-Path $PSScriptRoot 'agent-token.ps1') -Mode verify | ConvertFrom-Json
} finally {
  foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
}
if ($verify.app -notmatch '^([A-Za-z0-9-]+) \(ID (\d+)\)$' -or $Matches[2] -ne $AppId) { throw 'The key does not belong to that App.' }
$login = "$($Matches[1])[bot]"
$userId = (Invoke-RestMethod -Uri "https://api.github.com/users/$([uri]::EscapeDataString($login))").id

New-Item -ItemType Directory -Force -Path $Installed | Out-Null
foreach ($file in 'git-credential-agent.sh', 'agent-token.ps1') { Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $Installed -Force }
$script = (Join-Path $Installed 'git-credential-agent.sh').Replace('\', '/')
if ($script.Contains("'")) { throw "The clone's path contains a quote: $script" }
$Helper = "!f() { s='$script'; if [ -f `"`$s`" ]; then sh `"`$s`" `"`$@`"; else git credential-manager `"`$@`"; fi; }; f"

# A token cached under the name used before the cache was per repository.
Remove-Item -LiteralPath (Join-Path (Split-Path -Parent $keyPath) "agent-app-$AppId.token.dpapi") -ErrorAction SilentlyContinue
git config --local rails.agentApp.id $AppId
git config --local rails.agentApp.keyFile $keyPath
git config --local rails.agentApp.login $login
git config --local rails.agentApp.userId $userId

$PSNativeCommandUseErrorActionPreference = $false
git config --local --unset-all $HelperKey 2>$null
$PSNativeCommandUseErrorActionPreference = $true
git config --local --add $HelperKey ''
git config --local --add $HelperKey $Helper
Write-Host "Agent identity on for this clone: $login (user $userId). New Claude Code sessions push, commit and use gh as it."
Write-Host "Token can: $($verify.token_permissions)"
