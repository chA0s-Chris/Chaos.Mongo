#!/bin/bash
# Managed by repo-baseline (https://github.com/chA0s-Chris/repo-baseline). Do not edit; change it there.
set -eEuo pipefail
trap 'exit 2' ERR
umask 077
export LC_ALL=C GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 GIT_TERMINAL_PROMPT=0
export GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=core.hooksPath GIT_CONFIG_VALUE_0=/dev/null
unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE GIT_CONFIG_PARAMETERS GIT_ASKPASS

die() {
    echo "repo-baseline: $*" >&2
    exit 2
}

# The CI job supplies a fresh bare repository and a trusted copy of this script.
mode=${1-}
shift || die "Expected prepare or publish"
repository='' ref='' sha='' source='' result='' url=''
while (( $# )); do
    (( $# >= 2 )) || die "Missing argument"
    case $1 in
        --repository) repository=$2 ;;
        --branch) ref=$2 ;;
        --sha) sha=$2 ;;
        --source) source=$2 ;;
        --result) result=$2 ;;
        --push-url) url=$2 ;;
        *) die "Unknown option" ;;
    esac
    shift 2
done

# Only the final push may inherit the credential.
[[ $mode != prepare || ! -v REPO_BASELINE_SYNC_TOKEN ]] || die "Preparation must run without a push credential"
unset push_token
push_token=${REPO_BASELINE_SYNC_TOKEN-}
unset REPO_BASELINE_SYNC_TOKEN

for cmd in git jq; do
    command -v "$cmd" >/dev/null || die "Install $cmd on the runner"
done
[[ $ref == refs/heads/renovate/?* && $sha =~ ^[a-f0-9]{40}$ && -n $repository ]] || die "Invalid source"
git check-ref-format "$ref" || die "Invalid branch"
[[ $source == /* && $result == /* ]] || die "Expected absolute paths"

validate_event() {
    if [[ ${GITHUB_ACTIONS-} == true ]]; then
        [[ ${GITHUB_EVENT_NAME-} == pull_request && $repository == "${GITHUB_REPOSITORY-}" ]] || die "Invalid pull request"
        [[ -n ${GITHUB_EVENT_PATH-} ]] || die "Missing GITHUB_EVENT_PATH"
        [[ -n ${GITHUB_SERVER_URL-} ]] || die "Missing GITHUB_SERVER_URL"
        jq -e --arg repo "$repository" --arg ref "$ref" --arg sha "$sha" '
            .repository.full_name == $repo and .pull_request.head.repo.full_name == $repo and
            ("refs/heads/" + .pull_request.head.ref) == $ref and .pull_request.head.sha == $sha
        ' "$GITHUB_EVENT_PATH" >/dev/null || die "Pull request head mismatch"
        server=$GITHUB_SERVER_URL
        username=x-access-token
    elif [[ ${GITLAB_CI-} == true ]]; then
        [[ $repository == "${CI_PROJECT_PATH-}" ]] || die "Project mismatch"
        [[ -n ${CI_SERVER_URL-} ]] || die "Missing CI_SERVER_URL"
        server=$CI_SERVER_URL
        username=oauth2
        case ${CI_PIPELINE_SOURCE-} in
            push)
                [[ $ref == "refs/heads/${CI_COMMIT_BRANCH-}" && $sha == "${CI_COMMIT_SHA-}" ]] || die "Branch mismatch"
                ;;
            merge_request_event)
                [[ -n ${CI_PROJECT_ID-} ]] || die "Missing CI_PROJECT_ID"
                [[ ${CI_MERGE_REQUEST_SOURCE_PROJECT_ID-} == "$CI_PROJECT_ID" &&
                   ${CI_MERGE_REQUEST_PROJECT_ID-} == "$CI_PROJECT_ID" &&
                   $ref == "refs/heads/${CI_MERGE_REQUEST_SOURCE_BRANCH_NAME-}" ]] || die "Merge request source mismatch"
                case ${CI_MERGE_REQUEST_EVENT_TYPE-} in
                    detached) head=${CI_COMMIT_SHA-} ;;
                    merged_result) head=${CI_MERGE_REQUEST_SOURCE_BRANCH_SHA-} ;;
                    *) die "Unsupported merge request event" ;;
                esac
                [[ $head == "$sha" ]] || die "Merge request head mismatch"
                ;;
            *) die "Unsupported pipeline" ;;
        esac
    else
        die "Expected a GitHub or GitLab event"
    fi
}

git_source() {
    git --git-dir="$source" "$@"
}

validate_event
[[ $(git_source rev-parse --is-bare-repository) == true && $(git_source cat-file -t "$sha") == commit ]] ||
    die "Expected a fresh bare repository with the source commit"
base=$(git_source rev-parse "$sha^{tree}")
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT
cd "$scratch"

# Read the pins from Git objects, never through links in the checkout.
install_tool() {
    local manifest version
    command -v dotnet >/dev/null || die "Install the .NET 10 SDK or later"
    : > pins
    for manifest in dotnet-tools.json .config/dotnet-tools.json; do
        if git_source cat-file -e "$sha:$manifest" 2>/dev/null; then
            git_source show "$sha:$manifest" > manifest.json
            jq -e '.tools | type == "object"' manifest.json >/dev/null || die "Invalid $manifest"
            # Streaming also detects repeated identical keys, which ordinary JSON parsing merges.
            jq --stream -c 'select(length == 2 and (.[0] | length) == 3 and .[0][0] == "tools"
                and (.[0][1] | ascii_downcase) == "chaos.repobaseline" and .[0][2] == "version") | .[1]' \
                manifest.json >> pins
        fi
    done
    version=$(jq -ser 'select(length == 1) | .[0] | strings' pins) || die "Expected one Chaos.RepoBaseline pin"
    [[ $version =~ ^[0-9]+(\.[0-9]+){2,3}(-[0-9A-Za-z.-]+)?$ ]] || die "Expected an exact tool version"

    export DOTNET_CLI_HOME="$scratch" NUGET_PACKAGES="$scratch/packages" NUGET_HTTP_CACHE_PATH="$scratch/http"
    export REPO_BASELINE_CACHE="$scratch/profiles" DOTNET_CLI_TELEMETRY_OPTOUT=1
    echo '<configuration><packageSources><clear/><add key="nuget" value="https://api.nuget.org/v3/index.json"/></packageSources></configuration>' > nuget.config
    dotnet tool install Chaos.RepoBaseline --version "$version" --configfile "$scratch/nuget.config" --tool-path "$scratch/bin"
}

prepare() {
    mkdir -p "$result"
    ls -A "$result" > output-files
    [[ ! -s output-files ]] || die "Expected an empty result directory"
    install_tool
    git_source worktree add --quiet --detach target "$sha"
    git -C target status --porcelain --ignored --untracked-files=all > source-status
    [[ ! -s source-status ]] || die "Dirty source checkout"
    "$scratch/bin/repo-baseline" sync "$scratch/target"

    # Include newly synced files even if the consumer ignores them.
    git -C target add -f -A
    local tree state=unchanged
    tree=$(git -C target write-tree)
    if [[ $tree != "$base" ]]; then
        git_source diff --binary --full-index --no-ext-diff --no-textconv "$base" "$tree" > "$result/changes.patch"
        state=changed
    fi
    jq -n --arg repository "$repository" --arg ref "$ref" --arg sha "$sha" --arg tree "$tree" \
        --arg state "$state" '{$repository, $ref, $sha, $tree, $state}' > "$result/metadata.json"
    echo "Sync result: $state"
}

publish() {
    local meta="$result/metadata.json" patch="$result/changes.patch" tree state version commit
    [[ $server == https://* && $url == "$server/$repository.git" && $url != *@* ]] || die "Unexpected push URL"
    [[ -f $meta && ! -L $meta ]] || die "Missing preparation metadata"
    jq -se --arg repository "$repository" --arg ref "$ref" --arg sha "$sha" '
        length == 1 and (.[0] | .repository == $repository and .ref == $ref and .sha == $sha
        and (.state == "changed" or .state == "unchanged"))' "$meta" >/dev/null || die "Invalid result identity"
    state=$(jq -r .state "$meta")
    export GIT_INDEX_FILE="$scratch/index"
    git_source read-tree "$sha"
    if [[ $state == changed ]]; then
        [[ -s $patch && -f $patch && ! -L $patch ]] || die "Missing changes"
        git_source apply --cached --whitespace=nowarn "$patch"
        git_source diff --cached --quiet "$sha" -- .repo-baseline.json || die "Manifest changed"
    elif [[ -e $patch || -L $patch ]]; then
        die "Unexpected changes"
    fi
    tree=$(git_source write-tree)
    jq -e --arg tree "$tree" '.tree == $tree' "$meta" >/dev/null || die "Result tree mismatch"
    if [[ $state == unchanged ]]; then
        echo "Already synced"
        return
    fi
    [[ $base != "$tree" ]] || die "Empty change"
    if [[ -z $push_token ]]; then
        local setup=REPO_BASELINE_SYNC_TOKEN
        if [[ ${GITHUB_ACTIONS-} == true ]]; then setup="the GitHub App or $setup"; fi
        die "Configure $setup (https://github.com/chA0s-Chris/repo-baseline/blob/main/docs/layout-dotnet.md#renovate-sync) or run dotnet repo-baseline sync . and push the changes."
    fi

    version=$(git_source show "$sha:.repo-baseline.json" | jq -er '.version | strings')
    [[ $version =~ ^[[:alnum:]][[:alnum:].+-]*$ ]] || die "Invalid profile version"
    export GIT_AUTHOR_NAME='repo-baseline sync' GIT_AUTHOR_EMAIL=repo-baseline-sync@noreply.invalid
    export GIT_COMMITTER_NAME="$GIT_AUTHOR_NAME" GIT_COMMITTER_EMAIL="$GIT_AUTHOR_EMAIL"
    commit=$(git_source commit-tree "$tree" -p "$sha" -m "chore(deps): sync repo-baseline profiles to $version")

    # Git asks for the password only for this HTTPS push. Never persist it in the remote.
    # shellcheck disable=SC2016 # The helper reads the token in its own shell.
    if ! REPO_BASELINE_SYNC_TOKEN="$push_token" git_source -c credential.helper= -c credential.username="$username" \
        -c 'credential.helper=!f() { if test "$1" = get; then printf "password=%s\n" "$REPO_BASELINE_SYNC_TOKEN"; fi; }; f' \
        push --porcelain --force-with-lease="$ref:$sha" "$url" "$commit:$ref" > push.log; then
        if grep -q 'stale info' push.log; then
            die "Superseded by a branch update or deletion. Nothing pushed."
        fi
        cat push.log >&2
        die "Push failed"
    fi
    echo "Synced and pushed. The new pipeline checks the pushed commit."
    exit 1
}

case $mode in
    prepare) prepare ;;
    publish) publish ;;
    *) die "Expected prepare or publish" ;;
esac
