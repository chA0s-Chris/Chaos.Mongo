# Tamper Evidence Verifier

A standalone Python reference implementation of
[`docs/tamper-evidence-specification.md`](../../docs/tamper-evidence-specification.md), the byte-level format behind
Chaos.Mongo.EventStore's [tamper evidence](../../docs/tamper-evidence.md) feature. It reads raw BSON
exported with `mongodump`, recomputes the hash chains and Merkle trees itself using only the Python standard library,
and delegates verification of RFC 3161 timestamp tokens and CRL signatures to OpenSSL. Its purpose is to prove that
the specification is sufficient on its own: an independent third party can verify the evidence without Chaos.Mongo,
.NET or any proprietary tooling.

This tool is not part of the Chaos.Mongo library and ships no NuGet package; it is a reference verifier maintained
alongside the specification it implements.

## Requirements

- Python 3.8 or later (standard library only; no third-party packages are installed or imported).
- OpenSSL 1.1.1 or later available on `PATH` as `openssl`, for `openssl ts -verify` and `openssl crl` (developed and
  tested against OpenSSL 3.0).

## Usage

```bash
# Verify a stream and, optionally, its anchors from mongodump exports:
python3 verify.py check --events Orders_Events.bson --aggregate-type Order --aggregate-id <uuid> \
    [--anchors IntegrityAnchors.bson --leaves IntegrityAnchorLeaves.bson --evidence IntegrityAnchorEvidence.bson \
     [--evidence-chunks IntegrityAnchorEvidenceChunks.bson] \
     --trusted-root [NAME=]PEM ... [--policy NAME=OID ...] [--grace-hours HOURS] [--trusted-head SEQUENCE:DIGESTHEX]] \
    [--element-name NAME=STORED ...]

# Run the bundled test vectors against their expected values:
python3 verify.py vectors DIRECTORY
```

Repeat the entire `--trusted-root` option once per PEM. During a rotation, for example, use
`--trusted-root qualified-tsa=old-root.pem --trusted-root qualified-tsa=new-root.pem`.
Unnamed roots apply to every authority in addition to its named roots.

Both commands print a JSON report to stdout and exit with `0` when everything verifies, `1` when a check fails, and
`2` on a usage error or an unreadable input file.

Export all collections from a single consistent snapshot. Before citing a timestamp, require `check`
to exit with code 0. A successful stream check can have no covering leaves, so also confirm that the
same run reports a verified anchor with a valid inclusion proof, a `leafVersion` at or above the
target version and a valid token.

See [Verifying Independently](../../docs/tamper-evidence-specification.md#verifying-independently) in the
specification for the full option reference — including `--aggregate-type`, `--element-name`, trusted roots and
`--trusted-head` — and for the exact `mongodump` invocations that produce the input files.

## Testing

`python3 verify.py vectors DIRECTORY` replays the committed `spec/tamper-evidence/v1` vectors. `test_trusted_chain.py`
additionally unit-tests `matches_trusted_chain`'s Check A/Check B chain-trust validation directly, using throwaway
certificates built with the third-party `cryptography` package — a test-only dependency that `verify.py` itself never
imports.

[`requirements-test.txt`](requirements-test.txt) pins `cryptography` and its own dependencies to exact versions with
hashes. The pinned versions need a more recent Python than `verify.py` itself, currently 3.11 or later. Install them,
preferably into a virtual environment, and run the tests from this directory:

```bash
python3 -m pip install --require-hashes -r requirements-test.txt
python3 -m unittest test_trusted_chain.py -v
```

CI runs these tests on every pull request and on `main`, in the `verifier-tests` job of
[`ci.yml`](../../.github/workflows/ci.yml).

## Related documentation

- [Tamper Evidence Specification](../../docs/tamper-evidence-specification.md)
- [Tamper Evidence](../../docs/tamper-evidence.md)
