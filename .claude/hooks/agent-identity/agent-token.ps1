#!/usr/bin/env pwsh
#
# agent-token.ps1: short-lived GitHub tokens for the agent's own GitHub App (#987 step 5), so agent
# sessions push, comment and open PRs as `<app>[bot]` instead of the repository owner's login.
#
# Configured per clone, in the repository's local git config (never committed):
#   rails.agentApp.id       the App's numeric ID
#   rails.agentApp.keyFile  the App's private key, encrypted for this Windows user with DPAPI
#                           (ConvertFrom-SecureString output of the PEM text)
# With either missing, every mode fails with a message and no token, and the git credential mode
# hands the request to the next helper instead (see git-credential-agent.sh).
#
#   agent-token.ps1 -Mode token                      writes one installation token to stdout, for a
#                                                    caller that captures it (GH_TOKEN="$(...)")
#   agent-token.ps1 -Mode git-credential -Operation get|store|erase
#                                                    git's credential helper protocol on stdin/stdout
#   agent-token.ps1 -Mode verify                     checks the App and its installation and prints
#                                                    what the token may do; never the token itself
#
# The key is read into memory only. A minted token is cached, DPAPI-encrypted, next to the key (one
# file per App and repository), and reused until 10 minutes before it expires (GitHub gives an hour)
# or until git reports it refused (`erase`). Nothing here writes a token or
# the key to a log, the console or an error message; only `-Mode token` and `-Mode git-credential get`
# write a token, and only to stdout.
[CmdletBinding()]
param(
  [Parameter(Mandatory)][ValidateSet('token', 'git-credential', 'verify')][string]$Mode,
  [ValidateSet('get', 'store', 'erase')][string]$Operation = 'get'
)

$ErrorActionPreference = 'Stop'
$Api = 'https://api.github.com'

function Get-Config([string]$name) {
  $value = git config --get $name 2>$null
  if ($LASTEXITCODE -ne 0 -or -not $value) { throw "git config $name is not set; the agent identity is not configured for this clone." }
  return $value.Trim()
}

function Get-Repository {
  $url = (git remote get-url origin 2>$null)
  if ($url -notmatch 'github\.com[:/]([^/]+)/([^/]+?)(\.git)?$') { throw 'origin is not a github.com repository.' }
  return @{ Owner = $Matches[1]; Name = $Matches[2] }
}

function ConvertTo-Base64Url([byte[]]$bytes) {
  return [Convert]::ToBase64String($bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

function New-AppJwt([string]$appId, [string]$keyFile) {
  $secure = (Get-Content -LiteralPath $keyFile -Raw).Trim() | ConvertTo-SecureString
  $pem = [System.Net.NetworkCredential]::new('', $secure).Password
  $rsa = [System.Security.Cryptography.RSA]::Create()
  try {
    $rsa.ImportFromPem($pem)
    $now = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    # iat a minute back for clock drift; GitHub refuses an exp more than 10 minutes ahead.
    $header = ConvertTo-Base64Url ([Text.Encoding]::UTF8.GetBytes('{"alg":"RS256","typ":"JWT"}'))
    $payload = ConvertTo-Base64Url ([Text.Encoding]::UTF8.GetBytes((@{ iat = $now - 60; exp = $now + 540; iss = $appId } | ConvertTo-Json -Compress)))
    $signature = $rsa.SignData([Text.Encoding]::ASCII.GetBytes("$header.$payload"), [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
    return "$header.$payload.$(ConvertTo-Base64Url $signature)"
  } finally {
    $rsa.Dispose()
    $pem = $null
  }
}

function Invoke-GitHub([string]$method, [string]$path, [string]$bearer, $body = $null) {
  $request = @{
    Method = $method; Uri = "$Api$path"
    Headers = @{ Authorization = "Bearer $bearer"; Accept = 'application/vnd.github+json'; 'X-GitHub-Api-Version' = '2022-11-28' }
  }
  if ($null -ne $body) { $request.Body = ($body | ConvertTo-Json -Compress); $request.ContentType = 'application/json' }
  try {
    return Invoke-RestMethod @request
  } catch {
    # The message names the call and GitHub's status only: never the request, which carries the JWT.
    $status = $_.Exception.Response.StatusCode.value__
    throw "GitHub refused $method $path (HTTP $status)."
  }
}

function New-InstallationToken {
  $appId = Get-Config 'rails.agentApp.id'
  $keyFile = Get-Config 'rails.agentApp.keyFile'
  $repo = Get-Repository
  $jwt = New-AppJwt $appId $keyFile
  $installation = Invoke-GitHub GET "/repos/$($repo.Owner)/$($repo.Name)/installation" $jwt
  # Scoped to this one repository, whatever else the installation may reach.
  $minted = Invoke-GitHub POST "/app/installations/$($installation.id)/access_tokens" $jwt @{ repositories = @($repo.Name) }
  return @{ Minted = $minted; Installation = $installation; AppId = $appId; KeyFile = $keyFile; Jwt = $jwt; Repo = $repo }
}

function Get-CachePath {
  # One cache per App and repository: a token works for the one repository it was minted for.
  $appId = Get-Config 'rails.agentApp.id'
  $keyFile = Get-Config 'rails.agentApp.keyFile'
  $repo = Get-Repository
  return Join-Path (Split-Path -Parent $keyFile) "agent-app-$appId-$($repo.Owner)-$($repo.Name).token.dpapi"
}

function Get-Token {
  $cache = Get-CachePath
  if (Test-Path -LiteralPath $cache) {
    try {
      $cached = [System.Net.NetworkCredential]::new('', ((Get-Content -LiteralPath $cache -Raw).Trim() | ConvertTo-SecureString)).Password | ConvertFrom-Json
      # Unix seconds, so no time-zone reading can stretch the token's life.
      if ([long]$cached.expires_unix -gt [DateTimeOffset]::UtcNow.AddMinutes(10).ToUnixTimeSeconds()) { return $cached.token }
    } catch {
      Remove-Item -LiteralPath $cache -ErrorAction SilentlyContinue  # unreadable: mint a fresh one
    }
  }
  $result = New-InstallationToken
  # Invoke-RestMethod may hand back expires_at as a DateTime of either Kind; the cast honours it.
  $expires = ([DateTimeOffset]$result.Minted.expires_at).ToUnixTimeSeconds()
  $record = @{ token = $result.Minted.token; expires_unix = $expires } | ConvertTo-Json -Compress
  ConvertTo-SecureString $record -AsPlainText -Force | ConvertFrom-SecureString | Set-Content -LiteralPath $cache -NoNewline
  return $result.Minted.token
}

function Read-CredentialRequest {
  $fields = @{}
  foreach ($line in ([Console]::In.ReadToEnd() -split "`r?`n")) {
    if ($line -match '^([^=]+)=(.*)$') { $fields[$Matches[1]] = $Matches[2] }
  }
  return $fields
}

switch ($Mode) {
  'token' {
    [Console]::Out.Write((Get-Token))
  }
  'git-credential' {
    # store does nothing: the token is minted, never saved by git. erase (git saw the token
    # refused) drops the cached token, so the next request mints a fresh one.
    if ($Operation -eq 'store') { exit 0 }
    $request = Read-CredentialRequest
    if ($request.protocol -ne 'https' -or $request.host -ne 'github.com') { exit 0 }
    if ($Operation -eq 'erase') {
      try { Remove-Item -LiteralPath (Get-CachePath) -ErrorAction SilentlyContinue } catch { }  # not configured: nothing cached
      exit 0
    }
    [Console]::Out.Write("username=x-access-token`npassword=$(Get-Token)`n")
  }
  'verify' {
    $result = New-InstallationToken
    $app = Invoke-GitHub GET '/app' $result.Jwt
    $permissions = $result.Minted.permissions
    $report = [ordered]@{
      app = "$($app.slug) (ID $($app.id))"
      installation = $result.Installation.id
      installed_on = $result.Installation.account.login
      repository_selection = $result.Installation.repository_selection
      token_repositories = @($result.Minted.repositories | ForEach-Object { $_.full_name }) -join ', '
      token_expires_at = $result.Minted.expires_at
      token_permissions = ($permissions.PSObject.Properties | Sort-Object Name | ForEach-Object { "$($_.Name)=$($_.Value)" }) -join ', '
      can_write_checks_or_statuses = ($permissions.checks -eq 'write' -or $permissions.statuses -eq 'write')
    }
    $report | ConvertTo-Json
    if ($report.can_write_checks_or_statuses) { Write-Error 'The agent App can write checks or statuses, so it could post the gate. Remove that permission.'; exit 1 }
  }
}
