#!/usr/bin/env bash
# Pulls the MongoDB test image once per CI job, before the test processes start. Each test project would otherwise
# pull it in its own process at the same time and, when the registry refuses a request, fail within seconds after
# Testcontainers' short retries.
#
# With TESTCONTAINERS_HUB_IMAGE_NAME_PREFIX set, Testcontainers asks for the image under the prefixed name, such as
# mirror.gcr.io/mongo:8.0.40. The script pulls that name first. The mirror fetches tags it has not cached from Docker
# Hub on demand, and that fetch can fail, such as with 429 Too Many Requests. The script then pulls the image from
# Docker Hub with the job's login and tags it with the prefixed name, which the tests then find locally. The Ryuk
# sidecar is left to Testcontainers and comes from the mirror without this fallback, so every run depends on the
# mirror serving it. That is deliberate: its tag comes from the Testcontainers package, and pre-pulling it would mean
# keeping a copy of that tag here. Every Testcontainers user pulls it, so the mirror is unlikely to lack it.
#
# CHAOSMONGO_MONGODB_IMAGE selects the constant in tests/MongoDbTestImages.cs the same way MongoDbTestImages.Selected
# does.
set -euo pipefail

case "${CHAOSMONGO_MONGODB_IMAGE:-}" in
    MinimumSupported | Primary | Latest) selector="$CHAOSMONGO_MONGODB_IMAGE" ;;
    *) selector=Primary ;;
esac

image=$(sed -nE "s/^[[:space:]]*public const String ${selector} = \"([^\"]+)\";.*/\1/p" tests/MongoDbTestImages.cs)
if [[ -z "$image" ]]; then
    echo "::error::tests/MongoDbTestImages.cs defines no image constant named ${selector}."
    exit 1
fi

# Pulls $1, retrying after each delay that follows it. Returns non-zero when every attempt failed.
pull() {
    local reference=$1
    shift
    local delays=("$@")
    for ((attempt = 1; ; attempt++)); do
        if docker pull --quiet "$reference"; then
            return 0
        fi

        if ((attempt > ${#delays[@]})); then
            echo "::warning::Pulling ${reference} failed ${attempt} times."
            return 1
        fi

        local delay=${delays[attempt - 1]}
        echo "::warning::Pulling ${reference} failed (attempt ${attempt}); retrying in ${delay} s."
        sleep "$delay"
    done
}

prefix="${TESTCONTAINERS_HUB_IMAGE_NAME_PREFIX:-}"
if [[ -z "$prefix" ]]; then
    pull "$image" 10 30 60 || { echo "::error::Could not pull ${image}."; exit 1; }
    exit 0
fi

mirrored="${prefix%/}/${image}"
if pull "$mirrored" 10; then
    exit 0
fi

echo "::warning::${prefix%/} did not serve ${image}; pulling it from Docker Hub instead."
if ! pull "$image" 10 30 60; then
    echo "::error::Could not pull ${image} from ${prefix%/} or from Docker Hub."
    exit 1
fi
docker tag "$image" "$mirrored"
