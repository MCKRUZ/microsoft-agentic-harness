#!/usr/bin/env bash
# fingerprint.sh: the fingerprint of a PR's own changes, and which of its merges resolved a conflict
# (#987 step 4; the choice of fingerprint and the 73-merge test behind it are in
# documentation/design/987-review-gate-proposal.md, "Blocker 2").
#
#   fingerprint.sh <repo-url> <base-ref> <pr-number> <head-sha> <out.json>
#
# It fetches the base branch and the PR's head into a new, empty bare repository and reads them as
# DATA: nothing is checked out, no hook or config comes with a fetch, and `--no-ext-diff
# --no-textconv` keep any diff driver a .gitattributes names from running. merge-tree reads merge
# attributes, but a custom merge driver needs config this repository does not have. GH_TOKEN, when
# set, is passed to git through the environment (private repositories), never on the command line.
#
# Writes {head, base, fingerprint, commits: [{sha, parents, conflict}]}:
#   fingerprint  git patch-id --verbatim of the diff from the merge base to the head (3 context lines).
#                It stays the same through an update-from-main merge that does not touch the PR's
#                changes, and changes with any edit to them, whitespace included. "" when the PR
#                changes nothing.
#   commits      every commit from the merge base to the head. A merge is `conflict: true` when its
#                tree differs from git's own automatic merge of its parents (a resolved conflict or a
#                hand edit inside the merge), or when it has more than two parents.
# Any failure exits non-zero and writes nothing; the gate then cannot check a sign-off this run.
set -euo pipefail

[ "$#" -eq 5 ] || { echo "usage: fingerprint.sh <repo-url> <base-ref> <pr> <head-sha> <out.json>" >&2; exit 2; }
URL="$1" BASE_REF="$2" PR="$3" HEAD="$4" OUT="$5"
case "$PR" in *[!0-9]*|"") echo "bad PR number" >&2; exit 2 ;; esac
[[ "$HEAD" =~ ^[0-9a-f]{40}$ ]] || { echo "bad head SHA" >&2; exit 2; }
git check-ref-format "refs/heads/$BASE_REF" || { echo "bad base ref" >&2; exit 2; }

G="$(mktemp -d)"
trap 'rm -rf -- "$G"' EXIT
git init -q --bare "$G"
if [ -n "${GH_TOKEN:-}" ]; then
  export GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=http.extraHeader
  GIT_CONFIG_VALUE_0="AUTHORIZATION: basic $(printf 'x-access-token:%s' "$GH_TOKEN" | base64 | tr -d '\n')"
  export GIT_CONFIG_VALUE_0
fi
git -C "$G" fetch -q --no-tags "$URL" "+refs/heads/$BASE_REF:refs/gate/base" "+refs/pull/$PR/head:refs/gate/head"
FETCHED="$(git -C "$G" rev-parse refs/gate/head)"
[ "$FETCHED" = "$HEAD" ] || { echo "the PR's head moved to $FETCHED while the gate ran" >&2; exit 1; }

MB="$(git -C "$G" merge-base refs/gate/base "$HEAD")"
FP="$(git -C "$G" diff --binary --full-index --no-renames --no-ext-diff --no-textconv "$MB" "$HEAD" \
  | git -C "$G" patch-id --verbatim | cut -d' ' -f1)"
[ -z "$FP" ] || [[ "$FP" =~ ^[0-9a-f]{40}$ ]] || { echo "unexpected patch-id '$FP'" >&2; exit 1; }

LINES="$G/commits.txt"
git -C "$G" rev-list --parents "$MB..$HEAD" | while read -r SHA P1 P2 REST; do
  CONFLICT=false
  if [ -n "$REST" ]; then
    CONFLICT=true
  elif [ -n "$P2" ]; then
    set +e
    AUTO="$(git -C "$G" merge-tree --write-tree --no-messages "$P1" "$P2")"
    RC=$?
    set -e
    [ "$RC" -le 1 ] || { echo "merge-tree failed on $SHA" >&2; exit 1; }
    [ "${AUTO%%$'\n'*}" = "$(git -C "$G" rev-parse "$SHA^{tree}")" ] || CONFLICT=true
  fi
  printf '%s %s %s %s\n' "$SHA" "$CONFLICT" "$P1" "$P2 $REST"
done > "$LINES"

jq -Rn --arg head "$HEAD" --arg base "$MB" --arg fp "$FP" '{head: $head, base: $base, fingerprint: $fp, commits: [inputs
  | split(" ") | map(select(. != "")) | {sha: .[0], conflict: (.[1] == "true"), parents: .[2:]}]}' < "$LINES" > "$OUT.tmp"
mv -- "$OUT.tmp" "$OUT"
