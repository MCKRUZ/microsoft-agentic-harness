#!/usr/bin/env pwsh
#
# agent-identity.tests.ps1: the agent identity (#987 step 5) never puts its token where a human's
# login lives, and never quietly acts as the human. No secret is needed: every case stops before a
# token would be minted.
#   * Outside Claude Code, git's every credential request reaches the human's own helper unchanged.
#   * Inside Claude Code, `store` and `erase` reach nobody, so the agent's token is never saved as the
#     human's login; a request for another host mints nothing.
#   * The SessionStart hook writes nothing for a clone without the identity, and only plain, checked
#     values for one with it.
#   * The gh wrapper fails rather than fall back to the human's login.
#
# Run:  pwsh -NoProfile -File .claude/hooks/tests/agent-identity.tests.ps1

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

$identity = Join-Path (Split-Path -Parent $PSScriptRoot) 'agent-identity'
$helper = Join-Path $identity 'git-credential-agent.sh'
$sessionStart = Join-Path $identity 'session-start.sh'
$ghWrapper = Join-Path $identity 'shims/gh'
$script:Failures = 0
$script:Ran = 0

function Assert-True([string]$Name, [bool]$Condition) {
  $script:Ran++
  if ($Condition) { Write-Host "  PASS  $Name" -ForegroundColor Green }
  else { $script:Failures++; Write-Host "  FAIL  $Name" -ForegroundColor Red }
}

$root = Join-Path ([IO.Path]::GetTempPath()) "agent-identity-$PID"
New-Item -ItemType Directory -Path $root -Force | Out-Null
$repo = Join-Path $root 'repo'
git init -q $repo
$fakeBin = Join-Path $root 'fakebin'
New-Item -ItemType Directory -Path $fakeBin -Force | Out-Null
$calls = Join-Path $root 'fallback-calls.txt'
# A stand-in for the human's credential manager: it records each call and answers `get`. The `r is
# stripped because this file is checked out with CRLF everywhere, and `#!/bin/sh<CR>` will not run.
Set-Content -LiteralPath (Join-Path $fakeBin 'git-credential-fake') -NoNewline -Value (@"
#!/bin/sh
echo "`$1" >> '$($calls -replace '\\', '/')'
cat > /dev/null
[ "`$1" = get ] && printf 'username=human\npassword=human-secret\n'
exit 0
"@ -replace "`r", '')
$realGhCalls = Join-Path $root 'real-gh-calls.txt'
Set-Content -LiteralPath (Join-Path $fakeBin 'gh') -NoNewline -Value "#!/bin/sh`necho called >> '$($realGhCalls -replace '\\', '/')'`n"
if (-not $IsWindows) { chmod +x (Join-Path $fakeBin 'git-credential-fake') (Join-Path $fakeBin 'gh') }
$sep = [IO.Path]::PathSeparator
$env:PATH = "$fakeBin$sep$env:PATH"
git -C $repo config rails.agentApp.fallback fake

function Invoke-Helper([string]$operation, [string]$hostName = 'github.com') {
  Push-Location $repo
  try { return ("protocol=https`nhost=$hostName`n" | sh $helper $operation) -join "`n" } finally { Pop-Location }
}
function Get-FallbackCalls { if (Test-Path $calls) { (Get-Content $calls) -join ',' } else { '' } }

Write-Host 'Outside Claude Code, the human''s helper gets everything'
Remove-Item Env:CLAUDECODE -ErrorAction SilentlyContinue
git -C $repo config rails.agentApp.id 123
$out = Invoke-Helper get
Assert-True 'get reaches the human''s helper' ($out -match 'username=human' -and (Get-FallbackCalls) -eq 'get')
Invoke-Helper store | Out-Null
Invoke-Helper erase | Out-Null
Assert-True 'store and erase reach the human''s helper' ((Get-FallbackCalls) -eq 'get,store,erase')

Write-Host 'Inside Claude Code without the identity configured, nothing changes'
Remove-Item $calls -ErrorAction SilentlyContinue
$env:CLAUDECODE = '1'
git -C $repo config --unset rails.agentApp.id
$out = Invoke-Helper get
Assert-True 'get still reaches the human''s helper' ($out -match 'username=human' -and (Get-FallbackCalls) -eq 'get')

Write-Host 'Inside Claude Code with the identity, nothing is stored or forwarded'
Remove-Item $calls -ErrorAction SilentlyContinue
git -C $repo config rails.agentApp.id 123
Assert-True 'store writes nothing and reaches nobody' ((Invoke-Helper store) -eq '' -and (Get-FallbackCalls) -eq '')
Assert-True 'erase writes nothing and reaches nobody' ((Invoke-Helper erase) -eq '' -and (Get-FallbackCalls) -eq '')
Assert-True 'a get for another host mints nothing and reaches nobody' ((Invoke-Helper get 'example.com') -eq '' -and (Get-FallbackCalls) -eq '')
Push-Location $repo
$tokenOut = pwsh -NoProfile -NonInteractive -File (Join-Path $identity 'agent-token.ps1') -Mode token 2>$null
$tokenCode = $LASTEXITCODE
Pop-Location
Assert-True 'a token request with no key configured fails and prints nothing' ($tokenCode -ne 0 -and -not $tokenOut)

Write-Host 'The SessionStart hook'
$envFile = Join-Path $root 'claude-env.sh'
function Invoke-SessionStart {
  Set-Content -LiteralPath $envFile -Value ''
  $env:CLAUDE_ENV_FILE = $envFile
  Push-Location $repo
  try { sh $sessionStart 2>$null | Out-Null } finally { Pop-Location }
  return (Get-Content -LiteralPath $envFile -Raw).Trim()
}
git -C $repo config --unset rails.agentApp.id
Assert-True 'writes nothing for a clone without the identity' ((Invoke-SessionStart) -eq '')
git -C $repo config rails.agentApp.id 123
git -C $repo config rails.agentApp.login "evil'; touch pwned; '[bot]"
git -C $repo config rails.agentApp.userId 42
Assert-True 'writes nothing when the recorded login is not a bot login' ((Invoke-SessionStart) -eq '')
git -C $repo config rails.agentApp.login 'example-agent[bot]'
$written = Invoke-SessionStart
Assert-True 'puts its gh first on PATH and names the real gh' ($written -match 'RAILS_REAL_GH=' -and $written -match 'agent-identity/shims')
Assert-True 'commits as the bot''s noreply address' ($written -match "GIT_AUTHOR_EMAIL='42\+example-agent\[bot\]@users\.noreply\.github\.com'")
$resolved = sh -c ". '$($envFile -replace '\\', '/')'; command -v gh"
Assert-True 'after the env file runs, gh is the wrapper' ($resolved -match 'agent-identity/shims/gh$')

Write-Host 'The gh wrapper never falls back to the human''s login'
git -C $repo config --unset rails.agentApp.keyFile 2>$null
$env:RAILS_REAL_GH = (Join-Path $fakeBin 'gh')
Push-Location $repo
sh $ghWrapper pr list 2>$null | Out-Null
$code = $LASTEXITCODE
Pop-Location
Assert-True 'with no token it fails and never runs the real gh' ($code -ne 0 -and -not (Test-Path $realGhCalls))
Remove-Item Env:RAILS_REAL_GH
Push-Location $repo
sh $ghWrapper pr list 2>$null | Out-Null
$code = $LASTEXITCODE
Pop-Location
Assert-True 'with no real gh named it fails' ($code -ne 0)

Write-Host 'A session started from an agent command never takes a shim for the real gh'
$shimDir = Split-Path -Parent $ghWrapper
$env:PATH = "$shimDir$sep$env:PATH"
$written = Invoke-SessionStart
Assert-True 'with a shims folder first on PATH, the recorded real gh is not a shim' ($written -match 'RAILS_REAL_GH=' -and $written -notmatch "RAILS_REAL_GH='[^']*agent-identity[/\\]shims")
$env:RAILS_REAL_GH = (Join-Path $fakeBin 'gh')
$written = Invoke-SessionStart
Assert-True 'an inherited real gh is kept' ($written -match "RAILS_REAL_GH='[^']*fakebin[/\\]gh'")
$env:RAILS_REAL_GH = $ghWrapper
$written = Invoke-SessionStart
Assert-True 'an inherited shim is not' ($written -match 'RAILS_REAL_GH=' -and $written -notmatch "RAILS_REAL_GH='[^']*agent-identity[/\\]shims")
Push-Location $repo
$err = (sh $ghWrapper pr list 2>&1) -join "`n"
$code = $LASTEXITCODE
Pop-Location
Assert-True 'the wrapper refuses a RAILS_REAL_GH that is itself' ($code -ne 0 -and $err -match 'names a shim')
Remove-Item Env:RAILS_REAL_GH
$env:PATH = ($env:PATH -split [regex]::Escape($sep) | Where-Object { $_ -ne $shimDir }) -join $sep

Write-Host 'configure.ps1 writes nothing when the App cannot be verified'
$cfgRepo = Join-Path $root 'cfg'
git init -q $cfgRepo
git -C $cfgRepo remote add origin https://github.com/o/r.git
$badKey = Join-Path $root 'bad-key.dpapi'
Set-Content -LiteralPath $badKey -Value 'not a key'
Push-Location $cfgRepo
pwsh -NoProfile -NonInteractive -File (Join-Path $identity 'configure.ps1') -AppId 1 -KeyFile $badKey *> $null
$code = $LASTEXITCODE
Pop-Location
$cfgWritten = (git -C $cfgRepo config --local --get-regexp '^(rails|credential)\.') -join ','
Assert-True 'a failed verify exits non-zero and writes no config and no helper copy' (
  $code -ne 0 -and -not $cfgWritten -and -not (Test-Path -LiteralPath (Join-Path $cfgRepo '.git/agent-identity')))

Write-Host 'The token cache (Windows: the cache is DPAPI-encrypted)'
if ($IsWindows) {
  $keyFile = Join-Path $root 'key.dpapi'
  Set-Content -LiteralPath $keyFile -Value 'not a key'  # so a token can come only from the cache
  git -C $repo config rails.agentApp.keyFile $keyFile
  git -C $repo remote add origin https://github.com/o/r.git
  $cacheFile = Join-Path $root 'agent-app-123-o-r.token.dpapi'
  function Set-Cache([string]$path, [hashtable]$record) {
    ConvertTo-SecureString ($record | ConvertTo-Json -Compress) -AsPlainText -Force | ConvertFrom-SecureString | Set-Content -LiteralPath $path -NoNewline
  }
  function Get-CachedToken {
    Push-Location $repo
    try { return (pwsh -NoProfile -NonInteractive -File (Join-Path $identity 'agent-token.ps1') -Mode token 2>$null) } finally { Pop-Location }
  }
  $now = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
  Set-Cache $cacheFile @{ token = 'cached-token'; expires_unix = $now + 3000 }
  Assert-True 'a live cached token for this repository is reused' ((Get-CachedToken) -eq 'cached-token')
  Set-Cache $cacheFile @{ token = 'cached-token'; expires_unix = $now - 60 }
  Assert-True 'an expired cached token is not used' (-not (Get-CachedToken))
  Set-Cache $cacheFile @{ token = 'cached-token'; expires_at = [DateTime]::UtcNow.AddMinutes(50).ToString('o') }
  Assert-True 'a cache entry without unix expiry is not used' (-not (Get-CachedToken))
  Remove-Item -LiteralPath $cacheFile -ErrorAction SilentlyContinue
  Set-Cache (Join-Path $root 'agent-app-123-o-other.token.dpapi') @{ token = 'other-repo-token'; expires_unix = $now + 3000 }
  Assert-True 'another repository''s cached token is not used' (-not (Get-CachedToken))
  Set-Cache $cacheFile @{ token = 'cached-token'; expires_unix = $now + 3000 }
  Invoke-Helper erase | Out-Null
  Assert-True 'erase (git saw the token refused) drops the cached token' (-not (Test-Path -LiteralPath $cacheFile))
} else {
  Write-Host '  SKIP  not Windows'
}

Remove-Item Env:CLAUDE_ENV_FILE, Env:CLAUDECODE -ErrorAction SilentlyContinue
Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
Write-Host ''
Write-Host "$($script:Ran - $script:Failures)/$($script:Ran) passed"
if ($script:Failures -gt 0) { exit 1 }
