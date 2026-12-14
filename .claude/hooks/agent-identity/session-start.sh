#!/bin/sh
# session-start.sh: a Claude Code SessionStart hook that gives the session the agent's own GitHub
# identity (#987 step 5). It does nothing unless this clone set `rails.agentApp.id` (configure.ps1),
# so a fresh clone of the template is unaffected.
#
# It appends plain shell to CLAUDE_ENV_FILE, which Claude Code runs before every Bash command:
#   * shims/ goes first on PATH, so `gh` runs shims/gh, which hands the real gh a short-lived App token
#     for that one call (RAILS_REAL_GH names the real one);
#   * commits are authored and committed as `<app>[bot]`.
# No token or key is ever written here: shims/gh mints one per call. PowerShell commands do not run
# this file, so they keep the owner's login; the human-only guard still reads them.
[ -n "${CLAUDE_ENV_FILE:-}" ] || exit 0
git config --get rails.agentApp.id >/dev/null 2>&1 || exit 0
login="$(git config --get rails.agentApp.login)" || { echo "agent identity: rails.agentApp.login is not set; run configure.ps1" >&2; exit 0; }
user_id="$(git config --get rails.agentApp.userId)" || { echo "agent identity: rails.agentApp.userId is not set; run configure.ps1" >&2; exit 0; }
printf '%s' "$user_id" | grep -Eq '^[0-9]+$' && printf '%s' "$login" | grep -Eq '^[A-Za-z0-9-]+\[bot\]$' \
  || { echo "agent identity: unexpected login or user id in git config" >&2; exit 0; }
real_gh="$(command -v gh)" || { echo "agent identity: gh is not installed" >&2; exit 0; }
bin="$(cd "$(dirname "$0")/shims" && pwd)"
case "$real_gh$bin" in *"'"*) echo "agent identity: a path contains a quote" >&2; exit 0 ;; esac
email="$user_id+$login@users.noreply.github.com"
cat >> "$CLAUDE_ENV_FILE" <<ENV
export RAILS_REAL_GH='$real_gh'
case ":\$PATH:" in *':$bin:'*) ;; *) export PATH='$bin':"\$PATH" ;; esac
export GIT_AUTHOR_NAME='$login' GIT_AUTHOR_EMAIL='$email' GIT_COMMITTER_NAME='$login' GIT_COMMITTER_EMAIL='$email'
ENV
