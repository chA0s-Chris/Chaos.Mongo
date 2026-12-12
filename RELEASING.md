# Releasing

This guide is for the maintainer. It covers the steps of a release that the Release workflow does not take on its own.

## Ship the public API

Each `src/` project declares its public API in `PublicAPI.Shipped.txt` and `PublicAPI.Unshipped.txt`. Pull requests
add new API to the unshipped file. Removed API is marked there with `*REMOVED*` if it is in the shipped file; an entry
that is only in the unshipped file is deleted. When a release ships that API, fold the unshipped file into the shipped
one:

```bash
bash build.sh FoldPublicApi
```

The target adds every unshipped entry to `PublicAPI.Shipped.txt`, deletes the entries marked `*REMOVED*`, sorts the
shipped entries ordinally and leaves only `#nullable enable` in `PublicAPI.Unshipped.txt`. If a removed entry is not
shipped or an added entry already is, it fails and changes no file.

Fold before every stable release, and before the release candidate that freezes a major version's API. Merge the
result through a pull request before dispatching the release, so the tagged commit carries the folded files.

## Run the Release workflow

Dispatch the **Release** workflow from `main` in GitHub Actions and enter the version without a leading `v`, for
example `1.2.3` or `1.2.3-rc.1`. A version with a prerelease part is published as a prerelease.

The workflow checks the version and existing tags and packages, runs the complete CI workflow including `pack-check`,
packs and signs the packages, pushes them to nuget.org and creates the tag and the GitHub release. For a stable
release, it also opens a pull request that adds the release notes to `CHANGELOG.md`; review and merge it.

After an interruption, use "Re-run failed jobs" on the same run, which completes the missing steps at the same commit.
Once the `publish` job has started, do not dispatch the version again, because `main` may have moved. If the run failed
before that and the commit needs a fix, merge the fix and dispatch the version again.

## Update the package validation baseline

With `PackageValidationBaselineVersion` set in `src/Directory.Build.props`, package validation compares each package
with that version. The property is not set before 1.0.0;
[#307](https://github.com/chA0s-Chris/Chaos.Mongo/issues/307) adds it. After every stable release is published to
nuget.org, set it to that version, so the next release is checked against it. Package validation downloads the baseline
package, so the version must be on nuget.org first.

Package validation then fails `Pack` and `PackCheck` on any breaking change against the baseline. When a new major
version breaks API on purpose, record those breaks in the project's `CompatibilitySuppressions.xml`, which
`dotnet pack -p:Version=<new version> -p:ApiCompatGenerateSuppressionFile=true` generates. Without the version, the
file can also record an assembly version lower than the baseline's, and `Pack` then fails on that unnecessary entry.
When the baseline moves to that major version, delete the file or generate it again, because its entries no longer
apply.

## Release 1.0

1. Fix what the published `v1.0.0-rc.3` turns up. New or removed API goes into `PublicAPI.Unshipped.txt` as usual.
2. Fold the public API before `1.0.0`; see [Ship the public API](#ship-the-public-api).
   `src/Chaos.Mongo.GridFS/PublicAPI.Unshipped.txt` still holds the whole GridFS API, so the fold is required even if
   no other package gains entries.
3. Release `1.0.0`. When it ships, update the supported-versions table in `SECURITY.md`: remove the prerelease row
   and the "once 1.0 is released" qualifier of the 1.x row, so that the 1.x row replaces it.
4. Set `PackageValidationBaselineVersion` to `1.0.0`, tracked in
   [#307](https://github.com/chA0s-Chris/Chaos.Mongo/issues/307).
