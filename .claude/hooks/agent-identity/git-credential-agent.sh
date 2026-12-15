#!/bin/sh
# git-credential-agent.sh: git's credential helper for a clone with an agent identity (#987 step 5).
#
# Inside a Claude Code session (CLAUDECODE=1) with `rails.agentApp.id` configured, git gets a
# short-lived token for the agent's GitHub App, so the agent pushes as `<app>[bot]`; git's `store` is
# ignored, so the token is never saved, and `erase` (git saw the token refused) drops the cached one. Everywhere else (a human's terminal, an IDE, a
# desktop git client) every request goes unchanged to the helper named in `rails.agentApp.fallback`
# (default `manager`, Git Credential Manager), so a human's own login is used and kept as before.
#
# This must be the ONLY helper for github.com in the clone: git sends `store` to every helper on its
# list, and a second one would save the agent's token as the human's login. configure.ps1 sets the
# list up that way, and installs a copy of this file and agent-token.ps1 in the clone's git folder for
# git to run, so a checked-out branch cannot change them. pwsh starts only in the agent branch, so a
# desktop client never flashes a console window.
operation="$1"
fallback="$(git config --get rails.agentApp.fallback 2>/dev/null)"
fallback="${fallback:-manager}"

if [ "${CLAUDECODE:-}" = "1" ] && git config --get rails.agentApp.id >/dev/null 2>&1; then
  exec pwsh -NoProfile -NonInteractive -File "$(dirname "$0")/agent-token.ps1" -Mode git-credential -Operation "$operation"
fi
exec git "credential-$fallback" "$operation"
