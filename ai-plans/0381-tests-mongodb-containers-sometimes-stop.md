# Tests: MongoDB containers sometimes stop while starting because of a race with mongosh

> Issue: [#381](https://github.com/chA0s-Chris/Chaos.Mongo/issues/381)

## Rationale

Now and then, a MongoDB test container exits during its start, and every integration test of that project fails with `container … is not running`. The image sets `HOME=/data/db`, and its entrypoint changes the owner of everything below `/data/db` under `set -e`. Meanwhile, Testcontainers already runs `mongosh` in the same container to find out when it can initiate the replica set. `mongosh` creates and deletes lock files in `$HOME/.mongodb/mongosh`. If such a file disappears while the entrypoint processes it, the entrypoint exits before it starts `mongod`.

With `HOME` outside `/data/db`, this `mongosh` no longer touches the files that the entrypoint processes. The benchmark containers and the Testcontainers sample in `docs/testing.md`, which library users copy, start MongoDB the same way and get the same setting.

## Acceptance Criteria

- [x] Every MongoDB container that the test projects start runs with `HOME=/tmp`: the four `MongoDbTestContainer` classes and the container in `RestrictedRoleIntegrationTests`.
- [x] The two benchmark containers built with `MongoDbBuilder` (`EventStoreAppendBenchmarks` and the single-node topology of the load tests) and the sample in `docs/testing.md` also run with `HOME=/tmp`.
- [x] A comment at each setting names the race between the entrypoint and the `mongosh` that Testcontainers runs during the start, so that the setting isn't removed as unnecessary.
- [x] The implementer provokes the race on all three images in `MongoDbTestImages` by creating and deleting files in `$HOME/.mongodb/mongosh` while a container with root credentials starts, at least five times per image and `HOME` value. With the image's default `HOME`, at least one container across the three images stops because a file disappeared while the entrypoint processed it. With `HOME=/tmp`, all containers start.
- [x] The implementer checks a running container of each of the five changed builders: no file below `/data/db` belongs to root, and the `mongosh` files of Testcontainers are in `/tmp/.mongodb`. For comparison, in one container with the default `HOME`, root owns files in `/data/db/.mongodb`.
- [x] The load test, a benchmark and the documented sample run successfully, and their containers pass the same file check.
- [x] The class comment of `RestrictedRoleIntegrationTests` no longer says that the shared test container runs without authentication.
- [x] The complete test suite passes on all three images.

## Technical Details

- Add `.WithEnvironment("HOME", "/tmp")` to each builder, next to the existing `GLIBC_TUNABLES` setting. The builders already repeat their settings and comments, so this needs no shared helper.
- The entrypoint also runs `mongosh` itself to create the root user, because all of these containers have root credentials (Testcontainers sets them by default). It does this as the `mongodb` user, for which `gosu` resets `HOME` to `/data/db`. `/data/db/.mongodb` therefore still exists after the change. This is harmless, because the entrypoint has finished changing owners by then. Only the `mongosh` that Testcontainers runs, as root, overlaps with that step.
- There is no automated test, because only the test setup changes and no product behavior. The comments protect the setting, and the checks above verify it.
- Starting a failed container again is not part of this change. This cause doesn't need it, and it would hide other start failures.
- The three-node topology of the load tests keeps the default `HOME`. It uses a plain `ContainerBuilder` without root credentials and runs `mongosh` only after `mongod` has logged that it waits for connections, so the race can't occur there.
- Production code and packages stay unchanged.

PR/MR description must include:

- The cause of the race, and the results of the provoked starts with both `HOME` values.
