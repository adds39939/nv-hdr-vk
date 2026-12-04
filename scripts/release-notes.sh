#!/usr/bin/env bash
# Writes the notes of a release, in Markdown, to stdout:
#
#   scripts/release-notes.sh v1.0.0              the notes of the tag v1.0.0
#   scripts/release-notes.sh v1.0.0 HEAD         the notes v1.0.0 would have if it were tagged at HEAD now
#
# The notes are the commits of the release, newest first: those since the version tagged before it, or all of them
# for the first. The install guide is not in them: it is a file of the release, and in its archive. A final version
# (1.0.0) counts from the final version before it, so its list includes what its release candidates had; a
# pre-release (1.0.0-rc.1) counts from any version before it. In a GitHub Actions run the list ends with a link to
# the comparison on GitHub.
set -euo pipefail
# In bash 5.2, & in the replacement of ${var//pattern/replacement} stands for what matched: not here.
shopt -u patsub_replacement 2> /dev/null || true

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
tag="${1:-}"
[[ "$tag" =~ ^v([0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?)$ ]] || {
    echo "usage: scripts/release-notes.sh <tag, like v1.0.0> [<commit>]: '$tag' is not a version tag" >&2
    exit 2
}
prerelease="${BASH_REMATCH[2]}"
commit="${2:-$tag}"
git -C "$root" rev-parse -q --verify "$commit^{commit}" > /dev/null || {
    echo "there is no commit $commit" >&2
    exit 2
}

# The version tagged before this one: of the versions tagged on the commit or its ancestors, the highest that is
# lower than this one (so a v1.0.0 on the same commit is not the one before a v1.0.0-rc.2). Versions are compared as
# GNU sort -V compares them once the pre-release's hyphen is a tilde, which sorts before the end: 1.0.0~rc.2 comes
# before 1.0.0, and rc.10 after rc.9.
order() { local v="${1#v}"; printf '%s' "${v/-/\~}"; }
previous="$(
    {
        printf '%s\t%s\n' "$(order "$tag")" "="
        git -C "$root" tag --merged "$commit" --list 'v*' | while read -r other; do
            [[ "$other" =~ ^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ && "$other" != "$tag" ]] || continue
            [[ -n "$prerelease" || "$other" != *-* ]] || continue
            printf '%s\t%s\n' "$(order "$other")" "$other"
        done
    } | sort -t $'\t' -k1,1V | awk -F '\t' '$2 == "=" { print previous; exit } { previous = $2 }'
)"

echo "## Changes"
echo
if [[ -n "$previous" ]]; then
    range="$previous..$commit"
    echo "Since $previous:"
else
    range="$commit"
    echo "Every commit up to this first release:"
fi
echo

url=""
[[ -n "${GITHUB_SERVER_URL:-}" && -n "${GITHUB_REPOSITORY:-}" ]] && url="$GITHUB_SERVER_URL/$GITHUB_REPOSITORY"

# A release's notes hold at most 125,000 characters: the list stops short of 100,000, and says how many older commits
# it left out.
budget=100000
count=0
shown=0
while IFS=$'\t' read -r short full subject; do
    count=$((count + 1))
    subject="${subject//&/&amp;}"
    subject="${subject//</&lt;}"
    subject="${subject//>/&gt;}"
    if [[ -n "$url" ]]; then
        line="- $subject ([$short]($url/commit/$full))"
    else
        line="- $subject ($short)"
    fi
    if ((shown == count - 1 && budget > ${#line})); then
        echo "$line"
        budget=$((budget - ${#line} - 1))
        shown=$count
    fi
done < <(git -C "$root" log --no-merges --format=$'%h\t%H\t%s' "$range")

((count > 0)) || echo "- (none)"
((shown == count)) || echo "- and $((count - shown)) older commits"
if [[ -n "$url" && -n "$previous" ]]; then
    # Up to the tag; for notes of a tag still to be made, up to the commit it would be on.
    target="$tag"
    [[ "$commit" == "$tag" ]] || target="$(git -C "$root" rev-parse "$commit")"
    echo
    echo "Full comparison: $url/compare/$previous...$target"
fi
