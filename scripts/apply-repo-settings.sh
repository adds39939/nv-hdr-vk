#!/usr/bin/env bash
# Applies this repository's settings on GitHub. Safe to run again: it updates what is there.
#
#   scripts/apply-repo-settings.sh [owner/repo]
#
# - Pull requests merge by squash or rebase only, so history stays linear, and their branches are
#   deleted once merged.
# - master: never deleted or force-pushed, and kept linear, for everyone. Changes come through a
#   pull request that passes CI; repository admins may push directly.
# - Version tags (v*): only repository admins create them, and nobody moves or deletes them.
# - Security: dependency alerts, secret scanning with push protection, private vulnerability
#   reports, and approval before an outside contributor's pull request runs workflows.
#
# Rulesets and some of the security features need the repository to be public (or GitHub Pro).
# While it is private, the rest is applied and the script says what was left out.
set -euo pipefail

repo="${1:-$(gh repo view --json nameWithOwner --jq .nameWithOwner)}"
visibility="$(gh api "repos/$repo" --jq .visibility)"

gh api -X PATCH "repos/$repo" \
    -F allow_merge_commit=false -F allow_squash_merge=true -F allow_rebase_merge=true \
    -F delete_branch_on_merge=true -F has_wiki=false -F has_projects=false > /dev/null
echo "merging: squash or rebase only, branches deleted once merged"

gh api -X PUT "repos/$repo/vulnerability-alerts" > /dev/null
echo "security: dependency alerts on"

if [[ "$visibility" != public ]]; then
    echo "left out while the repository is $visibility: the rulesets for master and version tags," \
        "secret scanning, private vulnerability reports and approval for outside contributors." \
        "Run this again once it is public."
    exit 0
fi

admins='[{"actor_id": 5, "actor_type": "RepositoryRole", "bypass_mode": "always"}]'

# Creates the ruleset of that name, or brings the one there up to date.
ruleset() {
    local name="$1" target="$2" include="$3" rules="$4" bypass="$5" body id
    body="$(printf '{"name": "%s", "target": "%s", "enforcement": "active", "conditions": {"ref_name": {"include": ["%s"], "exclude": []}}, "rules": %s, "bypass_actors": %s}' \
        "$name" "$target" "$include" "$rules" "$bypass")"
    id="$(gh api "repos/$repo/rulesets" --jq ".[] | select(.name == \"$name\") | .id")"
    if [[ -n "$id" ]]; then
        gh api -X PUT "repos/$repo/rulesets/$id" --input - <<< "$body" > /dev/null
    else
        gh api -X POST "repos/$repo/rulesets" --input - <<< "$body" > /dev/null
    fi
    echo "ruleset: $name"
}

ruleset "master: history is kept" branch "~DEFAULT_BRANCH" \
    '[{"type": "deletion"}, {"type": "non_fast_forward"}, {"type": "required_linear_history"}]' '[]'

ruleset "master: changes pass CI in a pull request" branch "~DEFAULT_BRANCH" '[
    {"type": "pull_request", "parameters": {
        "required_approving_review_count": 0, "dismiss_stale_reviews_on_push": true,
        "require_code_owner_review": false, "require_last_push_approval": false,
        "required_review_thread_resolution": true, "allowed_merge_methods": ["squash", "rebase"]}},
    {"type": "required_status_checks", "parameters": {
        "strict_required_status_checks_policy": false,
        "required_status_checks": [
            {"context": "Build and test (ubuntu-latest)", "integration_id": 15368},
            {"context": "Build and test (windows-latest)", "integration_id": 15368},
            {"context": "NativeAOT publish and the layer through a loader (linux-x64)", "integration_id": 15368}]}}]' \
    "$admins"

ruleset "Version tags: made by admins" tag "refs/tags/v*" '[{"type": "creation"}]' "$admins"
ruleset "Version tags: never moved or deleted" tag "refs/tags/v*" '[{"type": "update"}, {"type": "deletion"}]' '[]'

gh api -X PATCH "repos/$repo" --input - > /dev/null <<'EOF'
{"security_and_analysis": {"secret_scanning": {"status": "enabled"}, "secret_scanning_push_protection": {"status": "enabled"}}}
EOF
gh api -X PUT "repos/$repo/private-vulnerability-reporting" > /dev/null
gh api -X PUT "repos/$repo/actions/permissions/fork-pr-contributor-approval" -f approval_policy=all_external_contributors > /dev/null
echo "security: secret scanning and push protection, private vulnerability reports, approval for outside contributors"
