#!/usr/bin/env bash
# Tests .github/scripts/pull-mongo-test-image.sh against doubles of docker and sleep. The docker double records every
# call and refuses the pulls whose image reference matches $FAILING_PULLS, only the first $FAILING_PULL_LIMIT of them
# when that is set. The sleep double records the delay and returns at once. Unless a test says otherwise, the script
# under test reads the real tests/MongoDbTestImages.cs.
#
# Usage: bash .github/scripts/tests/test-pull-mongo-test-image.sh
set -euo pipefail

REPO_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
readonly REPO_DIR
readonly SCRIPT="$REPO_DIR/.github/scripts/pull-mongo-test-image.sh"

WORK_DIR="$(mktemp -d)"
readonly WORK_DIR
trap 'rm -rf "$WORK_DIR"' EXIT

mkdir "$WORK_DIR/bin"
cat >"$WORK_DIR/bin/docker" <<'EOF'
#!/usr/bin/env bash
printf 'docker %s\n' "$*" >>"$DOUBLE_CALLS"
if [[ $1 == pull && -n ${FAILING_PULLS:-} && ${*: -1} =~ $FAILING_PULLS ]]; then
    failures=$(($(cat "$DOUBLE_CALLS.failures" 2>/dev/null || echo 0) + 1))
    echo "$failures" >"$DOUBLE_CALLS.failures"
    if [[ -z ${FAILING_PULL_LIMIT:-} ]] || ((failures <= FAILING_PULL_LIMIT)); then
        exit 1
    fi
fi
EOF
cat >"$WORK_DIR/bin/sleep" <<'EOF'
#!/usr/bin/env bash
printf 'sleep %s\n' "$*" >>"$DOUBLE_CALLS"
EOF
chmod +x "$WORK_DIR/bin/docker" "$WORK_DIR/bin/sleep"

# Reads an image constant independently of the sed expression in the script under test.
image_constant() {
    grep -oP "public const String $1 = \"\K[^\"]+" "$REPO_DIR/tests/MongoDbTestImages.cs"
}

PRIMARY="$(image_constant Primary)"
readonly PRIMARY

passed=0
failed=0

indent() {
    sed 's/^/      /'
}

# Runs the script with the given environment assignments and compares its exit code and docker and sleep calls with
# the expected ones. The script runs in $RUN_DIR, by default the repository root.
#
# Usage: expect <name> <expected exit code> <expected calls, one per line> [VARIABLE=value...]
expect() {
    local name=$1 expected_status=$2 expected_calls=$3
    shift 3
    local calls="$WORK_DIR/calls" output="$WORK_DIR/output" status=0
    : >"$calls"
    rm -f "$calls.failures"

    (
        cd "${RUN_DIR:-$REPO_DIR}"
        env -u TESTCONTAINERS_HUB_IMAGE_NAME_PREFIX -u CHAOSMONGO_MONGODB_IMAGE -u FAILING_PULLS -u FAILING_PULL_LIMIT \
            PATH="$WORK_DIR/bin:$PATH" DOUBLE_CALLS="$calls" "$@" bash "$SCRIPT"
    ) >"$output" 2>&1 || status=$?

    if [[ $status == "$expected_status" && $(<"$calls") == "$expected_calls" ]]; then
        printf 'PASS %s\n' "$name"
        passed=$((passed + 1))
    else
        printf 'FAIL %s\n    expected exit code %s, got %s\n    expected calls:\n%s\n    actual calls:\n%s\n    output:\n%s\n' \
            "$name" "$expected_status" "$status" "$(indent <<<"$expected_calls")" \
            "$(indent <"$calls")" "$(indent <"$output")"
        failed=$((failed + 1))
    fi
}

expect "without a prefix, pulls the image from Docker Hub" 0 \
    "docker pull --quiet $PRIMARY"

expect "with a prefix, pulls the image from the mirror only" 0 \
    "docker pull --quiet mirror.gcr.io/$PRIMARY" \
    TESTCONTAINERS_HUB_IMAGE_NAME_PREFIX=mirror.gcr.io

expect "a trailing slash on the prefix makes no difference" 0 \
    "docker pull --quiet mirror.gcr.io/$PRIMARY" \
    TESTCONTAINERS_HUB_IMAGE_NAME_PREFIX=mirror.gcr.io/

expect "when the mirror fails once, retries it and neither pulls from Docker Hub nor tags" 0 \
    "docker pull --quiet mirror.gcr.io/$PRIMARY
sleep 10
docker pull --quiet mirror.gcr.io/$PRIMARY" \
    TESTCONTAINERS_HUB_IMAGE_NAME_PREFIX=mirror.gcr.io 'FAILING_PULLS=^mirror\.gcr\.io/' FAILING_PULL_LIMIT=1

expect "when Docker Hub fails twice without a prefix, succeeds on the third attempt" 0 \
    "docker pull --quiet $PRIMARY
sleep 10
docker pull --quiet $PRIMARY
sleep 30
docker pull --quiet $PRIMARY" \
    FAILING_PULLS=. FAILING_PULL_LIMIT=2

expect "when the mirror fails, pulls from Docker Hub and tags the image with the mirrored name" 0 \
    "docker pull --quiet mirror.gcr.io/$PRIMARY
sleep 10
docker pull --quiet mirror.gcr.io/$PRIMARY
docker pull --quiet $PRIMARY
docker tag $PRIMARY mirror.gcr.io/$PRIMARY" \
    TESTCONTAINERS_HUB_IMAGE_NAME_PREFIX=mirror.gcr.io 'FAILING_PULLS=^mirror\.gcr\.io/'

expect "when the mirror and Docker Hub fail, fails without tagging" 1 \
    "docker pull --quiet mirror.gcr.io/$PRIMARY
sleep 10
docker pull --quiet mirror.gcr.io/$PRIMARY
docker pull --quiet $PRIMARY
sleep 10
docker pull --quiet $PRIMARY
sleep 30
docker pull --quiet $PRIMARY
sleep 60
docker pull --quiet $PRIMARY" \
    TESTCONTAINERS_HUB_IMAGE_NAME_PREFIX=mirror.gcr.io FAILING_PULLS=.

expect "without a prefix, retries Docker Hub and then fails" 1 \
    "docker pull --quiet $PRIMARY
sleep 10
docker pull --quiet $PRIMARY
sleep 30
docker pull --quiet $PRIMARY
sleep 60
docker pull --quiet $PRIMARY" \
    FAILING_PULLS=.

for selector in MinimumSupported Primary Latest; do
    expect "CHAOSMONGO_MONGODB_IMAGE=$selector selects the $selector image" 0 \
        "docker pull --quiet mirror.gcr.io/$(image_constant "$selector")" \
        TESTCONTAINERS_HUB_IMAGE_NAME_PREFIX=mirror.gcr.io CHAOSMONGO_MONGODB_IMAGE="$selector"
done

expect "an unknown CHAOSMONGO_MONGODB_IMAGE selects the Primary image" 0 \
    "docker pull --quiet mirror.gcr.io/$PRIMARY" \
    TESTCONTAINERS_HUB_IMAGE_NAME_PREFIX=mirror.gcr.io CHAOSMONGO_MONGODB_IMAGE=Unknown

mkdir -p "$WORK_DIR/without-primary/tests"
printf '    public const String Latest = "mongo:9.0.9";\n' >"$WORK_DIR/without-primary/tests/MongoDbTestImages.cs"
RUN_DIR="$WORK_DIR/without-primary" expect "a missing image constant fails without calling docker" 1 \
    "" \
    TESTCONTAINERS_HUB_IMAGE_NAME_PREFIX=mirror.gcr.io CHAOSMONGO_MONGODB_IMAGE=Primary

printf '\n%d passed, %d failed\n' "$passed" "$failed"
((failed == 0))
