#!/usr/bin/env bash
# Makes a fresh-history snapshot of HEAD for the public repo.
#
#   tools/export-public.sh <target-dir>
#
# Extracts `git archive HEAD` into <target-dir> (which must not exist or be empty), removes what only describes the
# owner's way of working (not the app), then runs a deny check on the result. It exits non-zero and lists file:line
# when the snapshot holds anything it must not publish. It does not run `git init` and pushes nothing.
#
# Optional: FOCUS_PUBLIC_DENY=<file> adds terms to refuse (one per line, case-insensitive, `#` starts a comment). Keep
# that file outside the repo.
set -euo pipefail

if [ $# -ne 1 ]; then
  echo "usage: tools/export-public.sh <target-dir>" >&2
  exit 2
fi

# Resolve a path that may not exist yet to one absolute form (so Git Bash's /c/... and C:/... compare equal).
resolve() {
  local p=$1 rest="" next
  while [ ! -d "$p" ]; do
    next=$(dirname "$p")
    if [ "$next" = "$p" ]; then echo "FAIL: cannot resolve $1" >&2; exit 2; fi
    rest="/$(basename "$p")$rest"
    p=$next
  done
  echo "$(cd "$p" && pwd -P)$rest"
}
root=$(resolve "$(git rev-parse --show-toplevel)")
target=$(resolve "$1")
deny_file=""
if [ -n "${FOCUS_PUBLIC_DENY:-}" ]; then
  deny_file=$(resolve "$FOCUS_PUBLIC_DENY")
fi
cd "$root"
case "$target/" in
  "$root"/*) echo "FAIL: the target must be outside the repo." >&2; exit 2 ;;
esac
if [ -d "$target" ] && [ -n "$(ls -A "$target")" ]; then
  echo "FAIL: $target is not empty." >&2
  exit 2
fi
mkdir -p "$target"

if [ -n "$(git status --porcelain)" ]; then
  echo "warning: the working tree has uncommitted changes; the snapshot is of HEAD ($(git rev-parse --short HEAD)) only." >&2
fi

git archive HEAD | tar -x -C "$target"

# Paths that describe the owner's process, not the app. Links to them are fixed in the tree (the deny check below
# fails on a link that no longer resolves).
excluded=(
  OWNER_ACTIONS.md                  # the owner's to-do list
  docs/HANDOFF.md                   # orchestrator handoff notes
  docs/BRAVE_EXTENSION_NEXT.md      # internal next-steps notes
  docs/RECOVERY_NEXT.md             # internal next-steps notes
  .claude                           # the coding agent's settings
  .github/pull_request_template.md  # the owner's PR checklist
)
for p in "${excluded[@]}"; do rm -rf "${target:?}/$p"; done
find "$target" -type f \( -name '*PR_BODY*' -o -name '.pr-body*' -o -name '*.fix.py' \) -delete

# ---- deny check ----
fail=0
report() { echo "DENY: $1"; fail=1; }

# grep in the snapshot, output to a file. Exit 1 (no match) is fine; exit 2 (an error) stops the export.
scan() {
  local out=$1 rc=0
  shift
  (cd "$target" && grep -r -I -n "$@" .) >"$out" || rc=$?
  if [ "$rc" -gt 1 ]; then echo "FAIL: grep failed (exit $rc); the deny check did not run." >&2; exit 2; fi
  sed -i 's#^\./##' "$out"
}

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
terms=$tmp/terms

# 1. Local paths and the optional deny list, in file contents and in file names. The built-in terms are written in two
#    pieces so that this file does not match itself.
printf '%s\n' \
  'C:\Users\Ad''min' \
  'D:\Focus-re''views' \
  'D:\Focus-bu''ilds' \
  'D:\Focus-sp''ikes' \
  'Desktop\Dev''eloper' >"$terms"
if [ -n "$deny_file" ]; then
  [ -f "$deny_file" ] || { echo "FAIL: FOCUS_PUBLIC_DENY=$FOCUS_PUBLIC_DENY is not a file." >&2; exit 2; }
  grep -v -E '^[[:space:]]*(#|$)' "$deny_file" | tr -d '\r' >>"$terms" || [ $? -eq 1 ]
fi
scan "$tmp/hits" -i -F -f "$terms"
if [ -s "$tmp/hits" ]; then
  report "a denied term is in the snapshot (file:line:text):"
  cut -c1-200 "$tmp/hits"
fi
(cd "$target" && find . -type f | sed 's#^\./##') >"$tmp/names"
rc=0
grep -i -F -f "$terms" "$tmp/names" >"$tmp/namehits" || rc=$?
if [ "$rc" -gt 1 ]; then echo "FAIL: grep failed (exit $rc); the deny check did not run." >&2; exit 2; fi
if [ -s "$tmp/namehits" ]; then
  report "a denied term is in a file name:"
  cat "$tmp/namehits"
fi

# 2. Any email address outside the allowed fictional domains (including unit-test fixtures for domain matching).
allowed='(^|[.])(example[.](com|org|net|de)|example|test|invalid|contoso[.]com|acme[.](com|co[.]uk|com[.]au)|notacme[.]com|acme[.]com[.]evil[.]net)$|^x[.]com$'
scan "$tmp/mails" -o -i -E '[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+([.][A-Za-z0-9-]+)*[.][A-Za-z]{2,}'
mails=$(awk -F: -v allowed="$allowed" '{ addr=$0; sub(/^[^:]*:[^:]*:/, "", addr); d=tolower(addr); sub(/^.*@/, "", d);
        if (d !~ allowed) print $1 ":" $2 ": " addr }' "$tmp/mails")
if [ -n "$mails" ]; then
  report "an email address outside example.com/.org/.net, .example, .test, .invalid, contoso.com, acme.com or x.com:"
  echo "$mails"
fi

# 3. A relative Markdown link that no longer resolves (for example into a removed path).
dangling=""
while IFS= read -r md; do
  dir=$(dirname "$md")
  while IFS= read -r link; do
    path=${link%%#*}
    case "$path" in ''|http:*|https:*|mailto:*) continue ;; esac
    [ -e "$dir/$path" ] || dangling+="${md#"$target"/}: $link"$'\n'
  done < <(grep -o -E '\]\([^)[:space:]]+\)' "$md" | sed -E 's/^\]\((.*)\)$/\1/' || [ $? -eq 1 ])
done < <(find "$target" -type f -name '*.md')
if [ -n "$dangling" ]; then
  report "a Markdown link points at a file that is not in the snapshot:"
  printf '%s' "$dangling"
fi

if [ "$fail" -ne 0 ]; then
  echo "FAIL: fix the tree (or the deny list), commit, and export again. $target is not safe to publish." >&2
  exit 1
fi

echo "OK: snapshot of $(git rev-parse --short HEAD) in $target passed the deny check."
cat <<EOF

Next steps (by hand):
  cd "$target"
  git init -b main && git add -A && git commit -m "Focus, snapshot of $(git rev-parse --short HEAD)"
  git remote add origin <public repo URL> && git push -u origin main
EOF
