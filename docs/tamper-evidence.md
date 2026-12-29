# Tamper Evidence

Enable protection per aggregate type to detect broken event chains. Comparing a chain with retained
anchors can expose consistent rewrites or deletions within their coverage. A valid timestamp on a
covering anchor proves the event existed by that time. It cannot prove the event's creation date.

## Table of Contents

- [Threat Model, Guarantees and Limitations](#threat-model-guarantees-and-limitations)
- [Enabling Protection](#enabling-protection)
- [Anchoring](#anchoring)
  - [Authorities and Timing](#authorities-and-timing)
  - [Metrics](#metrics)
  - [Revocation Confirmation](#revocation-confirmation)
  - [Archiving Completed Anchors](#archiving-completed-anchors)
  - [Storage and Deployment](#storage-and-deployment)
- [Verifying](#verifying)
  - [Auditing Across a Rename](#auditing-across-a-rename)
  - [Reading Verification Results](#reading-verification-results)
  - [Repairing Derived Data](#repairing-derived-data)
  - [Verification-Only Hosts](#verification-only-hosts)
- [Erasing Personal Data](#erasing-personal-data)
- [MongoDB Roles](#mongodb-roles)
- [Exception Handling](#exception-handling)

## Threat Model, Guarantees and Limitations

- Every event is sealed into a per-stream hash chain over its stored bytes, recorded in a reserved `_integrity` element.
- Events written before protection was enabled are sealed retroactively by a background sweep.
- Anchoring builds a Merkle tree over changed stream heads across protected types. RFC 3161 authorities timestamp the **anchor digest** over the format version, sequence, previous digest and Merkle root.
- Personal data can be erased without breaking the chain or any anchor.
- The evidence uses open standards, and the [specification](tamper-evidence-specification.md) defines it at byte level, so it can be verified without Chaos.Mongo: the repository contains a Python [reference verifier](../tools/tamper-evidence-verifier/verify.py) that works on `mongodump` exports with OpenSSL.

With protection disabled, stored documents and append behavior are unchanged.

Tamper evidence helps an auditor detect changes. It cannot prevent a database administrator from
changing data or local evidence. A key controlled solely by the operator cannot independently
establish when the data existed. A trusted third-party timestamp can provide that time bound.

A chain alone exposes broken links, but someone who rewrites a stream consistently can recompute
its hashes. Compare with completed anchors covering the affected versions. If those too could be
replaced, retain independent originals or a trusted head outside MongoDB.

| Change | Detected by |
|---|---|
| Modifying, inserting or reordering events, changing a seal mode | Stream verification if the chain breaks. Compare consistent rewrites with retained covering anchors. |
| Deleting events followed by later events | Stream verification if the chain breaks. Compare consistent rewrites with retained covering anchors. |
| Deleting the newest events of a stream, or a whole stream | Comparison with completed anchors, for anchored versions |
| Rewriting or rolling back a stream consistently | Comparison with completed anchors, for anchored versions; if the anchors were rebuilt as well, only a trusted head or anchors replicated outside the database |
| Backdating events | A valid token bounds existence by its timestamp, possibly on a later covering anchor. It cannot authenticate the event's `CreatedUtc`. |
| Deleting or changing anchor leaves, also together with the streams they cover | Anchor-chain verification recomputes the Merkle root from the ordered stream heads. If only a stored inclusion proof changes and remains readable, the root can still match. Use stream or event verification to validate the proof for the leaf being checked. |
| Deleting the newest anchors together with the streams they cover | Only against a trusted head kept outside the database |
| Rebuilding or appending anchors consistently, for example to hide unanchored events from the completeness check | Only a trusted head kept outside the database, for anchors up to it, or anchors replicated when they completed: digests and roots involve no secret, and timestamp tokens (`VerifyEventAnchorAsync`) bound when an anchor existed, not who built it, so rebuilt anchors stamped again only show later token times |
| Changing a read model or checkpoint | Replay checks stored states excluding `CreatedUtc`. Missing checkpoints are not independently detected. Matching creation times show agreement only. |
| Erasing personal data without an erasure record | Stream verification reports it, without breaking the chain |
| Erasing personal data with a forged erasure record | Not by verification: an erasure record involves no secret, so one written by anyone with write access verifies like a genuine one. Check its `Reference` against the erasure request kept outside the database. Anchors bound when the record existed, and a record inserted below an anchored version shows in the comparison with completed anchors |

Limitations:

- A completed anchor covers a version when its leaf for the stream is at that version or later. Before that, a consistent rewrite or truncation can escape detection. Backlog and retries can extend this window beyond one interval.
- The caller can supply `CreatedUtc`. If it is unset, the store fills it at append time. Neither value proves when the event occurred. Monitor [anchoring delay](#metrics) to see whether anchoring keeps up.
- Retroactive sealing cannot establish creation time. The first covering anchor establishes coverage, but time evidence requires a valid token, possibly from a later covering anchor. Before first coverage, a suffix stripped of `_integrity` can be sealed again. The verifier reports an informational `Append` → `Retroactive` transition only when those modes occur on adjacent events. A suffix following a retroactively sealed event leaves no such transition, so its absence cannot rule out resealing.
- Use the [completion hook](#archiving-completed-anchors) to replicate every anchor to WORM storage. After independent validation, its sequence number and digest serve as the trusted head against which deleting the newest anchors becomes detectable.
- Renaming an aggregate class keeps its chains verifiable, because the genesis value uses the stored type name, but anchor leaves record the name configured when they were anchored, so the anchor coverage splits between the old and the new name.
- Verification detects changes to confirming CRLs that invalidate a token or leave its stored revocation status inconsistent with the evidence. A qualifying replacement CRL or removal of redundant evidence can go undetected, as can removing the CRLs and resetting the stored status together. Preserve anchors and their original evidence independently in WORM storage.
- Integrity of data outside MongoDB, such as blobs in object storage, is not covered. Include content hashes in your events.

## Enabling Protection

The examples use the same database, event types and collection prefix in the writer, anchoring and
audit processes. Use your own registered document types, including nullable marked members.

```csharp
using Chaos.Mongo;
using Chaos.Mongo.EventStore;

services.AddMongo("mongodb://localhost:27017", "myDatabase")
    .WithEventStore<DocumentAggregate>(eventStore => eventStore
        .WithEvent<DocumentShared>("DocumentShared", e => e
            .WithPersonalData(x => x.RecipientEmail)
            .WithPersonalData(x => x.Recipient.Name))
        .WithEvent<DocumentArchived>("DocumentArchived")
        .WithCollectionPrefix("Documents")
        .WithIntegrityProtection(protection => protection
            .WithSealingSweepInterval(TimeSpan.FromHours(24))
            .WithSealingChunkSize(1000)));
```

**Mark personal data before enabling protection.** Each marked value is committed to with a random salt instead of being hashed itself, which is what makes erasure possible later. A value sealed while it was not marked can never be erased without breaking the chain. Marked members must be mapped and nullable; paths may traverse embedded documents but not arrays, and arrays and complex objects are marked and erased as a whole. Element names are resolved through the class maps, so `[BsonElement]` renames are respected.

**Register class maps, serializers and conventions before the event store.** Marking personal data resolves the class maps of the marked members' types when the event store is registered, which freezes them. Register custom class maps, serializers and convention packs for those types first.

**Existing events** are sealed retroactively by a background sweep that runs once at startup and then at the configured interval, on one instance at a time. It is resumable and reports its progress through `IEventStoreIntegrity<TAggregate>.GetSealingStatusAsync`. An append to a stream with unsealed events seals up to one chunk of them first; more than one chunk of consecutive unsealed predecessors blocks the append until the sweep catches up. A pass that fails, or that loses the lock it holds while sealing, is retried after `WithSealingSweepRetryDelay` (default 1 minute) instead of waiting for the full `WithSealingSweepInterval`.

`IntegrityProtectionBuilder<TAggregate>` enables the sweep by default. `WithSealingSweepInterval`
defaults to 24 hours, `WithSealingChunkSize` to 1,000 events and `WithSealingSweepRetryDelay` to one
minute. `WithoutSealingSweep()` disables the hosted sweep. Inline sealing still operates on consecutive
unsealed predecessors, including a suffix after a sealed prefix.

Before the first pass, `GetSealingStatusAsync` returns `null`. On `IntegritySealingStatus`,
`PassStartedUtc` and `PassCompletedUtc` delimit a pass. `IsPassInProgress` means it started without
finishing. Track `StreamsChecked`, `StreamsSealed`, `EventsSealed` and `StreamsFailed`.
`IsCompleteWithoutFailures` requires completion and zero failures. The sweep also emits the
[malformed candidate counter](#metrics) even without anchoring.

**Unsealed events of an unregistered type are not sealed when the aggregate has personal data marked.** Sealing resolves an event's marked members from the type its discriminator names. When the discriminator is missing or names no registered event type, the sweep cannot know whether the event holds personal data, and a value sealed without a commitment could never be erased again without breaking the chain. The sweep therefore seals nothing of the chunk that holds the event, so the stream stays unsealed from that chunk's first event on. It logs the stream, counts it in `StreamsFailed`, and continues with the next stream. An append that encounters that event during sealing fails with a `MongoEventStoreException`. The sweep's log entry names the version and the stored discriminator. To resolve it, register the event type again with its stored discriminator, for example `WithEvent<OrderPlacedV1>("OrderPlacedV1")`, and mark its personal data if it holds any; the next pass then seals the stream. An event without a discriminator matches no registration: its discriminator has to be restored in the database before the stream can be sealed. An aggregate without marked personal data is not affected.

## Anchoring

Configure anchoring once per module. This dedicated worker disables the sealing sweep, which runs
on a separate host. Replace the example URL, certificate and policy with your authority's values.
`ArchiveAsync` is an application callback implementing the [archive contract](#archiving-completed-anchors).

```csharp
using System.Security.Cryptography.X509Certificates;
using Chaos.Mongo;
using Chaos.Mongo.EventStore;
using Chaos.Mongo.EventStore.Integrity;
using Microsoft.Extensions.DependencyInjection;

services.AddMongo("mongodb://localhost:27017", "myDatabase")
    .WithEventStore<DocumentAggregate>(eventStore => eventStore
        .WithEvent<DocumentShared>("DocumentShared", e => e
            .WithPersonalData(x => x.RecipientEmail)
            .WithPersonalData(x => x.Recipient.Name))
        .WithEvent<DocumentArchived>("DocumentArchived")
        .WithCollectionPrefix("Documents")
        .WithIntegrityProtection(p => p
            .WithSealingChunkSize(1000)
            .WithoutSealingSweep()))
    .WithIntegrityAnchoring(anchoring => anchoring
        .WithRfc3161TimestampAuthority("qualified-tsa", new Uri("https://tsa.example/timestamp"), tsa =>
        {
            tsa.TrustedRoots.Add(X509CertificateLoader.LoadCertificateFromFile("tsa-root.cer"));
            tsa.PolicyId = "1.2.3.4.5";
        })
        .WithInterval(TimeSpan.FromMinutes(5))
        .WithMinimumTimestampTokens(1)
        .WithRevocationGracePeriod(TimeSpan.FromHours(48))
        .WithDelayThreshold(TimeSpan.FromHours(1))
        .OnAnchorCompleted((sp, anchor, ct) =>
            ArchiveAsync(anchor, sp.GetRequiredService<IAnchorLeafReader>().ReadLeavesAsync(anchor.Id, ct), ct)));
```

The baseline uses the built-in HTTP client. For a named client, reference `Microsoft.Extensions.Http`
if the host does not provide it. Apply these two lines to the same registration at the indicated points.

```csharp
// Before services.AddMongo:
services.AddHttpClient("tsa");
// Inside the tsa configuration delegate:
tsa.HttpClientFactory = sp => sp.GetRequiredService<IHttpClientFactory>().CreateClient("tsa");
```

### Authorities and Timing

No authority is configured by default. Choose a timestamp service and policy that meet your audit
requirements. If you expect to present the evidence in court, check which timestamps the relevant
jurisdiction accepts. For an eIDAS-qualified timestamp, check the specific service's status in the
[EU Trusted List Browser](https://eidas.ec.europa.eu/efda/tl-browser/).
Independent authorities provide redundancy if one becomes unavailable or loses its qualification.

`IntegrityAnchoringBuilder.WithCollectionPrefix` defaults to `"Integrity"`. On each stamping attempt
the worker contacts each authority still missing a token. It retains earlier successes. Completion
requires `WithMinimumTimestampTokens` (default 1, at most the authority count). Failed authorities
are no longer retried for that anchor after completion, so configuring several can still yield one token.

Configure roots explicitly so changes to the system trust store cannot silently change which roots
you accept. The [timestamp rules](tamper-evidence-specification.md#timestamp-tokens)
define the recorded path and trust checks. .NET examines a single built path and can reject a token
when another candidate path would satisfy the rules.

- **Configuring an RFC 3161 authority.** `WithRfc3161TimestampAuthority(name, uri, configure)` creates
  `Rfc3161TimestampAuthorityOptions` through its internal constructor. `Name` and `Uri` are read-only.
  Set the remaining properties in `configure`.

  | Member | Default | Purpose |
  |---|---|---|
  | `AttemptTimeout` | 2 minutes | Longest time one attempt may spend on its HTTP work (the timestamp request and any CRL downloads) together, so a chain naming several dead locations cannot stall a run for their sum. |
  | `HttpClientFactory` | A client shared by all authorities without one, 30-second timeout | Builds the `HttpClient` used for requests and CRL downloads; receives the `IServiceProvider`, so it can resolve a named client from `IHttpClientFactory`. |
  | `MaximumClockSkew` | 5 minutes | Largest difference between a token's asserted time and the local time; a token outside it is rejected because its chain is validated at the asserted time. |
  | `MaximumResponseSize` | 16 MiB (16,777,216 bytes) | Largest timestamp response or CRL, in bytes, an attempt reads; a CRL above it counts as unavailable at that location. Raise it for a CA that publishes larger CRLs. |
  | `PolicyId` | `null` (any policy accepted) | Object identifier of the TSA policy tokens must be issued under; requested with every timestamp, and a token under another policy is rejected. |
  | `RevocationCheckTimeout` | 30 seconds | Longest time chain validation may spend on one online revocation check or CRL download outside the HTTP client. |
  | `RevocationMode` | `X509RevocationMode.Online` | How certificate revocation is checked when the token's chain is validated. |
  | `TrustedRoots` | required, at least one root | Roots the token's chain must end in; an empty collection throws `ArgumentException` when the authority or verification trust is registered, rather than silently falling back to the OS trust store, since qualified authorities often chain to roots outside it and a later change to that store could make a stored token's chain take another path. |

- **Network requests.** Building a certificate chain — for a token on receipt, and when verification or the background revocation confirmer rebuilds a chain stored earlier — never fetches a certificate to complete it, regardless of trust settings; an incomplete chain fails instead of making the process contact a location a certificate names. The built-in authority's own CRL downloads — when it obtains a token, and when the revocation confirmer later asks it for CRLs of a chain already rebuilt and compared to a trusted root — are limited to HTTP and HTTPS distribution points, bounded by `AttemptTimeout` and `MaximumResponseSize`. A token's chain can separately undergo the OS's own online revocation check outside that HTTP client at receipt, governed by `RevocationMode` and bounded by `RevocationCheckTimeout`; the chain rebuilt to compare against a trusted root — at receipt, for stored-token verification, and for the confirmer's preparatory rebuild — always uses `X509RevocationMode.NoCheck`, so none of those rebuilds trigger it.
- **Run cadence.** `WithInterval` defaults to 5 minutes. An anchor below the token threshold blocks new candidates. Backlog and retries can delay coverage beyond one interval. Request volume depends on anchors processed, missing tokens and retries. Idle runs without pending work need no stamps.
- **Anchor size.** `WithMaxLeavesPerAnchor` defaults to 100,000. Reads stop at batch boundaries, so the count can exceed the threshold by less than one batch. A separate batch limit can stop a run earlier, especially when changes repeat a stream. Remaining candidates wait for another run.
- **Implementing a custom `ITimestampAuthority`.** Register it with `WithTimestampAuthority(sp => new MyAuthority(...))` when an authority's API is not RFC 3161 over HTTP. The interface has three members:

  | Member | Purpose |
  |---|---|
  | `Name` | Identifies the authority in stored anchors; stable across restarts, because it is used to find the authority's trust settings for verification and to attribute stored tokens back to it. |
  | `GetRevocationListsAsync(certificateChain, issuedNotBeforeUtc, cancellationToken)` | Return `RevocationLists.Issued(lists)` with one DER-encoded CRL per HTTP(S) distribution point named by the chain's non-root certificates. Each CRL must include both `thisUpdate` and `nextUpdate`, each at or after `issuedNotBeforeUtc`. If a CRL was issued too early, return `RevocationLists.IssuedTooEarly(nextUpdateUtc)` to defer. Throw `TimestampAuthorityException` on retrieval failure. See [confirmation](#revocation-confirmation). |
  | `TimestampAsync(digest, algorithm, cancellationToken)` | Obtains and validates an RFC 3161 token over a SHA-256 digest (the only accepted algorithm) and returns it with the evidence captured at stamping time. Throws `TimestampAuthorityException` when no valid token could be obtained. |

  A custom authority must validate its response. The built-in client checks request correspondence,
  clock skew and configured revocation settings. Every implementation returns a `TimestampToken` with
  DER `Token`, UTC `TimestampUtc`, signer-first `CertificateChain` and `CertificateRevocationLists`.
  Shared receipt checks verify the token encoding, signature, digest imprint, timestamp agreement,
  signer, algorithms and chain structure. Trust and policy checks depend on the effective
  `TimestampAuthorityTrust` for that name. Without configured trust, a custom token can count toward
  completion yet fail later verification.

### Metrics

Authority failures do not block appends. Set `WithDelayThreshold` (default 1 hour) to flag slow
anchoring. Subscribe to `IntegrityMetrics.MeterName` (`Chaos.Mongo.EventStore.Integrity`).
The constants below are members of `IntegrityMetrics.Instruments`. Tag constants
`IntegrityMetrics.Tags.MalformedReason` and `IntegrityMetrics.Tags.Authority` identify the reasons
and issuing authorities respectively.

| Instrument | Type | Measures |
|---|---|---|
| `AnchorDelay` (`chaos.mongo.eventstore.anchoring.delay`) | Histogram (s) | Age of the oldest candidate seen, even if anchored during the run. On failure, the service uses the pending anchor's oldest candidate or the last known candidate when available. |
| `AnchorDelayExceeded` (`chaos.mongo.eventstore.anchoring.delay_exceeded`) | Counter | Runs after which the anchor delay exceeded its threshold. |
| `MalformedCandidatesSkipped` (`chaos.mongo.eventstore.anchoring.malformed_candidates_skipped`) | Counter | Skipped candidates tagged with `anchoring.malformed_reason`. Anchoring reports `AggregateId`, `Version` or `Hash`. The sealing sweep reports only `AggregateId`. |
| `RevocationConfirmationDelay` (`chaos.mongo.eventstore.anchoring.revocation_confirmation_delay`) | Histogram (s) | Age of the oldest token whose revocation status is unconfirmed. |
| `RevocationConfirmationDelayExceeded` (`chaos.mongo.eventstore.anchoring.revocation_confirmation_delay_exceeded`) | Counter | Runs after which the revocation confirmation delay exceeded its threshold. |
| `RevokedTimestamps` (`chaos.mongo.eventstore.anchoring.revoked_timestamps`) | Counter | Tokens whose chain a confirming CRL lists as revoked at or before the token's time, tagged `anchoring.authority`. |

Both jobs log skipped candidates. The sealing sweep also counts an unreadable aggregate ID in
`IntegritySealingStatus.StreamsFailed`. A malformed sealed predecessor can fail a stream during
sealing. That failure increments `StreamsFailed` without emitting a `Version` or `Hash` metric.
The sweep continues with later streams.

### Revocation Confirmation

The confirmer uses inherited RFC 3161 trust unless explicit verification trust replaces it. It rebuilds
the stored chain to a trusted root before contacting the authority. Missing trust or a failed rebuild
leaves confirmation pending. `WithRevocationGracePeriod` defaults to 24 hours. Grouped by authority
and certificate chain, due tokens share a CRL request with a cutoff of the earliest token time plus
the grace period. Each token is evaluated against its own cutoff.
`WithRevocationConfirmationDelayThreshold` defaults to 72 hours and must exceed the grace period.

Use `RevocationLists.IsIssuedTooEarly` to distinguish two cases where `Lists` is empty.

- If any CRL was issued too early, return `IssuedTooEarly(nextUpdateUtc)` with the earliest
  `nextUpdate` among those CRLs, in UTC. The worker defers until `NextUpdateUtc`, subject to the retry delay cap.
- If the chain names no distribution points, return `Issued` with an empty list.
  `IsIssuedTooEarly` is false and `NextUpdateUtc` is null.

If a CRL returned in `Issued` omits `nextUpdate` or places it before the request cutoff, the worker
logs a confirmation failure and retries later. The [independent verifier](tamper-evidence-specification.md#revocation)
allows stored CRLs without `nextUpdate`.

To confirm non-revocation the verifier needs qualifying CRLs at or beyond the verification cutoff.
A CRL issued strictly after token time can already establish revocation at or before that time, even
before the cutoff. This invalidates that token. Other valid tokens on the same anchor still count.
See [event verification](#verifying) for fallback when none remains.

### Archiving Completed Anchors

`OnAnchorCompleted` sets one callback, replacing any previous registration. Delivery is at least once
per anchor across hosts sharing the store. A single acknowledgement covers all hosts. Use one logical
write-once, read-many (WORM) archive or deliver to **every** required destination before returning.
Independent host-local copies can each miss anchors.

Make `ArchiveAsync` idempotent even for a single archive. The notifier records the acknowledgement
after the callback returns. If that write fails, the callback can receive the same anchor again.

The notifier catches up earlier completions in sequence order, with a fresh async DI scope per call.
It renews the anchoring lock and cancels the hook if renewal fails. An unresolved reference or callback
failure is logged and retried on the next run. This blocks later notifications while anchoring continues.

`ArchiveAsync` must implement [v1 validation](tamper-evidence-specification.md#anchors) on the exact bytes
it stores. The library's Merkle and encoding helpers are internal and the public verifier rereads MongoDB.

1. Copy the `CompletedAnchor`, including `Id`, `CreatedUtc`, `CompletedUtc`, `PeriodStartUtc`,
   `PeriodEndUtc`, `OldestCandidateUtc`, `HashAlgorithm` and all timestamp evidence.
2. Stream `AnchorLeaf` records through `IAnchorLeafReader.ReadLeavesAsync`. Check `AnchorId`,
   `AnchorSequence` and contiguous zero-based `Index` values. Count the streamed leaves and fail
   the hook if the total differs from `CompletedAnchor.LeafCount`. Rebuild `MerkleRoot` from the
   ordered stream heads (`AggregateType`, `AggregateId`, `Version`, `Hash`). Compare the rebuilt root
   byte for byte with the copied `CompletedAnchor.MerkleRoot`. Fail the hook if they differ.
   Validate each `Proof` or regenerate it from the checked leaves.
3. Recompute `AnchorDigest` from `FormatVersion`, `Sequence`, `PreviousDigest` and the checked root.
   Fail on a mismatch, incomplete evidence or storage failure. Return only after durable storage.
   Independently verify the chain and timestamps before trusting an archived head.

Each `AnchorTimestamp` includes `Authority`, `Token`, `CertificateChain`, `CertificateRevocationLists`,
`ObtainedUtc`, `TimestampUtc`, `RevocationStatus`, `RevocationStatusUtc`, `ConfirmingRevocationLists`,
`ConfirmationNotBeforeUtc` and optional `ConfirmationFailure`. `AnchorAuthorityFailure` identifies
the failed `Authority` in `AuthorityFailures`. It and `TimestampConfirmationFailure` expose
`FailureCount`, `LastFailure` and `LastFailureUtc`.

Completion does not wait for confirmation. Timestamps are usually `Unconfirmed` at notification,
but a token retained across retries may already be confirmed. Later confirmation sends no second
notification. Export the updated anchor and referenced evidence separately to preserve later CRLs.

### Storage and Deployment

**Evidence collections.** Tokens, certificate chains and CRLs are stored once per distinct content in `{Prefix}AnchorEvidence` and `{Prefix}AnchorEvidenceChunks`, referenced by hash from the anchors in `{Prefix}Anchors`; leaves and their inclusion proofs are stored in `{Prefix}AnchorLeaves`. Evidence is only ever inserted, so the anchoring role needs no `update` or `remove` on it.

**Operating requirements.** Anchoring collects the changed stream heads from a database-wide change stream:

- It needs a replica set or a sharded cluster, as the event store's transactions do; a single-node replica set suffices.
- The recovery scan uses MongoDB 5.1 snapshot cluster times, covered by the [MongoDB 7.0 baseline](requirements.md).
- The oplog window must cover the longest expected anchoring downtime plus a full recovery scan. Otherwise anchoring falls back to scanning all stream heads, which takes longer with millions of streams; a scan that outlasts the window repeats and is logged as an error.
- The anchoring credentials need the `changeStream` and `find` actions on the database.
- MongoDB-compatible services, such as Amazon DocumentDB or Azure Cosmos DB, restrict change streams and are not supported without verification.
- On sharded clusters, `mongos` merges the shards' change streams, which adds server load.
- Run configurators via `RunConfiguratorsOnStartup` or `IMongoConfiguratorRunner`. Grant `createIndex` on the configured anchor and leaf collections and `listIndexes` and `dropIndex` to reconcile conflicts. The indexes support sequence numbers, stream lookups and leaves by anchor. Without the leaf indexes, verification can scan the entire leaf collection. Keep these privileges separate from [runtime roles](#mongodb-roles).

## Verifying

With protection alone, resolve `IEventStoreIntegrity<TAggregate>` for the protected type to run
`VerifyStreamAsync` and `VerifyDerivedDataAsync` without anchor comparisons.

The full example below also requires `WithIntegrityAnchoring` or `WithIntegrityVerification` at
module level. Either registration makes `IAnchorVerifier` available for the anchor-chain check
and enables event-anchor and completeness checks. Without either, `VerifyEventAnchorAsync` returns
`NotChecked` and `CheckCompletenessAsync` throws `InvalidOperationException`.
Configure [verification trust](#verification-only-hosts) on a verification-only host.

**Trusted anchor heads.** `CheckCompletenessAsync` and `IAnchorVerifier.VerifyAnchorChainAsync` take an optional
`TrustedAnchorHead`, an anchor known from outside the database that the stored chain of anchors must still contain
unchanged — the defense against an attacker who deletes or rebuilds the newest anchors (see [threat model](#threat-model-guarantees-and-limitations)).
Build it from the digest and sequence number of an anchor already replicated to WORM storage, for example the one the
`OnAnchorCompleted` hook received and replicated:

```csharp
using Chaos.Mongo.EventStore.Integrity;

var trustedHead = new TrustedAnchorHead
{
    AnchorDigest = replicatedAnchor.AnchorDigest,
    Sequence = replicatedAnchor.Sequence
};
```

```csharp
var chain = await anchorVerifier.VerifyAnchorChainAsync(trustedHead);
var stream = await integrity.VerifyStreamAsync(documentId);
if (!stream.IsIntact)
{
    logger.LogError("Stream {Id} is broken at version {Version}: {Failure}", documentId, stream.FirstBrokenVersion, stream.Failure);
}

var anchor = await integrity.VerifyEventAnchorAsync(documentId, version);   // inclusion proof, digest and tokens
var derived = await integrity.VerifyDerivedDataAsync(documentId);           // read model and checkpoints by replay

await foreach (var finding in integrity.CheckCompletenessAsync(trustedHead)) // every event of the type anchored?
{
    // Unanchored, StreamDeleted, StreamTruncated, RetroactivelyProtected, Unsealed, MalformedEvent, AnchorChainBroken
}
```

Use one isolated, immutable restore of a consistent snapshot. The chain and event calls make independent
reads without a shared snapshot parameter. Live results assume unchanged evidence throughout.
The trusted head binds digests and leaf sets through its sequence. Claim corroboration only when
`chain.IsIntact`, `anchor.Status == EventAnchorStatus.Anchored` and the returned `Anchor.Sequence`
is at or below `trustedHead.Sequence`. Timestamp fallback can select a later anchor outside that bound.
The trusted head itself supplies no timestamp.

- `VerifyStreamAsync` recomputes the chain from the stored bytes, reports the first broken version, and returns every version's hash, previous hash, seal mode, sealing anchor and personal-data status. When anchoring or verification is configured, verified versions are also compared with the stream's leaves in completed anchors, whose inclusion proofs are checked, below the break for a broken chain. A leaf of the stream that cannot be read, or whose committed anchor cannot be read, breaks the stream as `AnchoredLeafInvalid`. When checking anchor coverage, also run `IAnchorVerifier.VerifyAnchorChainAsync` to bind the leaves to the anchor digests.
  The per-version data is held in memory. Result equality compares the verdict. `SequenceEqual` uses each element's equality rules, so it compares bytes and `UnrecordedErasure` records by value. For nested arrays or collection fields that use reference equality, compare their contents separately. For example, compare each pair of hashes with `SequenceEqual`.
- `VerifyEventAnchorAsync` walks from the requested `version` through the covering leaf version. It checks the leaf, inclusion proof, anchor digest and each token's signature, imprint, chain and revocation evidence. A valid token suffices even if another is revoked. Missing or corrupt token, certificate or CRL evidence invalidates that token. Only when no valid token remains does verification try later covering anchors. Other failures stop the search.
- `VerifyDerivedDataAsync` reads the stream, the read model and the checkpoints in one snapshot session, supported since MongoDB 5.0 and covered by the [7.0 baseline](requirements.md), so concurrent appends cause no false reports. It compares the states without `CreatedUtc`, which records the append time and cannot be derived from the events, and reports in `CreationTimeConsistent` whether the readable state documents agree on it.
- `CheckCompletenessAsync` is an audit operation over all streams of the type; its cost grows with events and leaves, and its memory with the largest stream and the number of completed anchors. It verifies the chain of anchors first, optionally against a trusted head, and reports event documents whose identifier or version cannot be read as `MalformedEvent`; they count as missing, so their stream may also be reported as truncated or deleted. It reads through two server cursors at the pace you consume the findings: a pause longer than the server's cursor timeout (10 minutes by default), or a long run of streams without leaves, can let a cursor expire with `MongoCursorNotFoundException`. Consume the findings promptly and run the check again in that case. The check covers presence and coverage, not contents: a document at an anchored version counts as present whatever it holds, so run stream verification as well to find replaced or relocated events.
- `IAnchorVerifier.VerifyAnchorChainAsync` verifies the chain of anchors of all types: sequence numbers, digests, every anchor's Merkle root recomputed from its stored leaves, and the completed status of every anchor but the newest and of every anchor up to a trusted head. Its cost grows with the number of leaves. It proves consistency only: timestamp tokens, which `VerifyEventAnchorAsync` verifies, bound when an anchor existed, not who built it, so detecting rebuilt anchors needs a trusted head or anchors replicated outside the database. The same holds for the coverage `CheckCompletenessAsync` reports.

### Auditing Across a Rename

The stored genesis type keeps the event chain verifiable. .NET selects leaves by `typeof(TAggregate).Name`.
New-name leaves still compare normally. `CheckCompletenessAsync` can miss a fully deleted stream when
only old-name leaves survive. Retain the original collections and enumerate stream IDs in completed
leaves under each historical name, including IDs absent from events.

For [independent verification](tamper-evidence-specification.md#verifying-independently), export events,
anchors, leaves, evidence and evidence chunks together from one consistent snapshot or isolated restore.
Run `check` for each ID and recorded name. `--aggregate-id` selects events and `--aggregate-type` selects
leaves by the name at anchoring. Only a later verified leaf in the same run at least as high as the
failed leaf can compensate for a timestamp-only failure. Success under another name cannot clear it.
Before asserting a time bound, require `check` to exit with code 0. A failed stream check can still
report a valid anchor, and a successful run can have no selected leaves. In that same successful run,
require a verified anchor with a valid inclusion proof, a `leafVersion` at or above the event version
and a valid token. The report omits the token time. Match the report's `sequence` to the exported
anchor's `Sequence` and the valid token's `authority` and array position to its entry in `Timestamps`.
Resolve `TokenHash` in the same export and read `genTime` from the DER token's `TSTInfo`.
Pass `--grace-hours 48` to match the examples here. The CLI defaults to 24 hours.

### Reading Verification Results

**Result members.** Only `StreamVerificationResult` overrides equality to compare the verdict — the first broken
version, its failure and the unrecorded erasures — rather than the per-version detail. The other records below
(`VerifiedEvent`, `EventAnchorVerificationResult`, `TimestampVerificationResult`, `DerivedDataVerificationResult`,
`AnchorChainVerificationResult`, `CompletenessFinding`) keep the compiler-generated record equality, which compares
byte arrays and collections by reference; two separately obtained instances holding equivalent hashes or lists are
not equal unless they share the same array/list instances (see `StreamVerificationResult`'s remarks).

`StreamVerificationResult` (from `VerifyStreamAsync`):

| Member | Description |
|---|---|
| `AnchorCoverageChecked` | An anchor verifier was configured. The count can still be zero. |
| `ComparedLeafCount` | Attempts, including a failed comparison. A positive count can accompany `AnchoredLeafInvalid`, `AnchoredVersionMissing` or `AnchoredHashMismatch`. Check `IsIntact` for the verdict. |
| `Events` | The integrity data (`VerifiedEvent`) of every version verified before the chain ended or broke, in version order. |
| `Failure` | Why the first broken version failed, or `null` when intact. |
| `FirstBrokenVersion` | The first version whose verification failed, or `null` when intact. |
| `IsIntact` | `true` when `FirstBrokenVersion` is `null`. |
| `SealModeTransitions` | Versions where the seal mode changes from `Append` to `Retroactive`; informational, does not affect `IsIntact`. |
| `UnrecordedErasures` | Erased values no later erasure event records; collected only for an intact stream. |

| `StreamVerificationFailure` | Meaning |
|---|---|
| `VersionGap` | Missing expected version. |
| `NotSealed` | No seal. |
| `MissingAggregateType` | Version 1 lacks a string aggregate type. |
| `MalformedIntegrity` | Unreadable integrity data or event fields required for verification. |
| `UnsupportedFormat` | Unsupported version or algorithm. |
| `PreviousHashMismatch` | Predecessor hash differs. |
| `HashMismatch` | Recomputed event hash differs. |
| `PersonalDataMismatch` | Salted value fails its commitment. |
| `ErasedPersonalDataPresent` | Salt missing but value retained. |
| `AnchoredVersionMissing` | Completed leaf covers a missing version, including a deleted stream. |
| `AnchoredHashMismatch` | Event hash differs from anchored hash. |
| `AnchoredLeafInvalid` | Invalid inclusion or unreadable selected leaf or committed anchor. |
| `EmptyStream` | No events and no earlier failure. Anchor findings take precedence. |
| `AggregateTypeMismatch` | Otherwise intact nonempty stream, verifier configured, zero leaf comparisons and a leaf for this ID under another type. |

`VerifiedEvent` (one entry of `StreamVerificationResult.Events`):

| Member | Description |
|---|---|
| `Hash` | The event's chain hash. |
| `PersonalData` | The state of each personal data value the event records. |
| `PreviousHash` | The predecessor's chain hash, or the stream's genesis value for version 1. |
| `SealMode` | `IntegritySealMode` (`Append` or `Retroactive`). |
| `SealingAnchor` | The completed covering anchor with the lowest sequence number found during leaf lookup, or `null` if none was found. A reference can be present even when no leaf was compared. Check `IsIntact` and `ComparedLeafCount` separately. |
| `Version` | The event version. |

Each `PersonalDataPathStatus` pairs a dotted BSON `Path` with its `Status`. An `UnrecordedErasure` identifies the affected `Version` and `Path`.

| `PersonalDataStatus` | Meaning |
|---|---|
| `Present` | Value and salt retained. |
| `ErasedWithRecord` | A later erasure event records the removal. |
| `ErasedWithoutRecord` | No later record. Investigate even on an intact chain. |

`EventAnchorVerificationResult` (from `VerifyEventAnchorAsync`):

| Member | Description |
|---|---|
| `Anchor` | `AnchorReference` (`AnchorId`, `Sequence`) for the successful anchor, a terminal non-token failure or the first covering anchor if all lack valid tokens. Null for `NotChecked`, `NotAnchored` or `AnchorDataUnreadable`. |
| `DegradedFromAnchor` | The earlier covering anchor the evidence degraded from, because every one of its tokens was invalid; `null` unless that happened before `Anchor` settled the result. Lets a caller tell the evidence degraded to a later anchor's time, rather than the event having been covered by only one anchor from the start. |
| `Failure` | Why the anchoring does not verify, set only when `Status` is `Failed`. |
| `LeafVersion` | The version of the stream's leaf in that anchor, or `null` when no anchor is named. |
| `Status` | The outcome (`Anchored`, `Failed`, `NotAnchored` or `NotChecked`). |
| `Timestamps` | The result (`TimestampVerificationResult`) for each of the anchor's tokens; empty when not verified. |

| `EventAnchorStatus` | Meaning |
|---|---|
| `NotChecked` | No verifier configured. |
| `NotAnchored` | No completed coverage found. Leaves of missing or uncommitted anchors are skipped, so later coverage can still win. Check against a trusted head for removed anchors. |
| `Anchored` | Verified coverage with at least one valid token. |
| `Failed` | Evidence failed verification or selected data was unreadable. |

| `EventAnchorFailure` | Meaning |
|---|---|
| `ChainBroken` | Broken chain between requested version and leaf. |
| `LeafHashMismatch` | Hash differs at the leaf version. |
| `InclusionProofInvalid` | Proof fails against the root. |
| `AnchorDigestMismatch` | Digest differs from recomputation. |
| `NoValidTimestamp` | All covering anchors failed solely for lack of valid tokens. |
| `AnchorDataUnreadable` | Unreadable selected leaf or committed anchor. Terminal, unlike invalid timestamp evidence. |

`TimestampVerificationResult` (one entry of `EventAnchorVerificationResult.Timestamps`):

| Member | Description |
|---|---|
| `Authority` | Name of the authority that issued the token. |
| `Failure` | Why the token is not valid, or `null` when it is. |
| `IsValid` | Whether the token is valid evidence for the anchor digest. |
| `RecomputedRevocationStatus` | The same recomputed value as `RevocationStatus`, exposed under its own name so a caller can read "what today's rule computes from the stored evidence" apart from `StoredRevocationStatus`'s historical value: the two can diverge, for example a chain with no CRL distribution points at all was stored as `Confirmed` under the rule in effect before `NoRevocationSource` existed and is not retroactively invalidated, but this field reports `NoRevocationSource` for it. |
| `RevocationStatus` | Recomputed from stored evidence, equal to `RecomputedRevocationStatus`. Read `IsValid` and `Failure` for the actual token verdict. |
| `StoredRevocationStatus` | Checked for [consistency with evidence](tamper-evidence-specification.md#revocation). Even a recomputed `NoRevocationSource` can accompany an invalid token. |
| `TimestampUtc` | The token's time as stored on the anchor. |

| `TimestampRevocationStatus` | Meaning |
|---|---|
| `Unconfirmed` | Insufficient confirmation, including mixed availability of sources. |
| `Confirmed` | Every non-root certificate names a source, timely CRLs cover every required source, and none shows a relevant revocation. |
| `Revoked` | Certificate revoked at or before token time. |
| `NoRevocationSource` | No non-root certificate lists a CRL distribution point. |

`DerivedDataVerificationResult` (from `VerifyDerivedDataAsync`):

| Member | Description |
|---|---|
| `Checkpoints` | The result (`CheckpointVerification`) for each stored checkpoint, in version order; empty for a broken chain. |
| `CreationTimeConsistent` | Whether the stored states agree on `CreatedUtc`. Only readable documents participate, including the read model and checkpoint states. A missing field counts as null. The result is `true` when zero or one document participates or a broken chain prevents comparison. Check `ReadModel` and `Checkpoints` separately for malformed state. |
| `IsConsistent` | `true` when the chain is intact, the read model and every checkpoint match it, and `CreationTimeConsistent` is `true`. |
| `ReadModel` | How the stored read model compares with the replayed state (`ReadModelStatus`). |
| `Stream` | The underlying `StreamVerificationResult`; derived data is only compared for an intact chain. |

Only surviving checkpoints are examined. `CreationTimeConsistent` measures agreement alone.
Each `CheckpointVerification` reports `Version`, `StateMatches`, `HashStatus` and `IsConsistent`.
The checkpoint is consistent when `StateMatches` is true and `HashStatus` is anything except `Mismatch`.
An absent hash (`Unverifiable`) therefore allows `CheckpointVerification.IsConsistent == true` when
the state matches. The overall `DerivedDataVerificationResult.IsConsistent` also depends on the
stream, read model, other checkpoints and creation times as described above.

| `ReadModelStatus` | Meaning |
|---|---|
| `NotChecked` | Broken stream prevented comparison. |
| `Matches` | Replay agrees or neither state exists. |
| `Differs` | The stored read model differs from replay, cannot be read, or exists but replay stopped at an unreadable event. |
| `Missing` | The read model is absent and replay either produced state or stopped at an unreadable event. |

| `CheckpointHashStatus` | Meaning |
|---|---|
| `Matches` | Matches event hash. |
| `Unverifiable` | The checkpoint and version are readable but no chain hash is recorded. This check comes before looking up the event. |
| `Mismatch` | The checkpoint or its version is unreadable, or a recorded hash is malformed, differs from the event hash or has no matching event. An unreadable version is reported as `0`. |

`AnchorChainVerificationResult` (from `IAnchorVerifier.VerifyAnchorChainAsync`):

| Member | Description |
|---|---|
| `AnchorCount` | Number of anchors that passed structural checks. The trusted digest is compared after the scan, so `TrustedHeadMismatch` can leave the entire chain counted, including anchors at and after `FirstBrokenSequence`. This count alone cannot establish a trusted prefix. |
| `Failure` | Why the first broken sequence number failed, or `null` when intact. |
| `FirstBrokenSequence` | The first sequence number whose verification failed, or `null` when intact. |
| `IsIntact` | `true` when `FirstBrokenSequence` is `null`. |

| `AnchorChainFailure` | Meaning |
|---|---|
| `SequenceGap` | Missing sequence. |
| `MalformedAnchor` | Unreadable, unsupported or prematurely pending anchor. |
| `PreviousDigestMismatch` | Previous digest differs. |
| `AnchorDigestMismatch` | Recomputed digest differs. |
| `TrustedHeadMissing` | Chain ends before retained sequence. |
| `TrustedHeadMismatch` | Digest at retained sequence differs. |
| `LeafSetMismatch` | Missing or damaged leaves or root mismatch. |

`CompletenessFinding` (one entry yielded by `CheckCompletenessAsync`); which members are populated depends on `Kind`:

| Member | Description |
|---|---|
| `Age` | For `Unanchored`, the age of the oldest unanchored event by `CreatedUtc`, or `null` when none records one. |
| `AggregateId` | The affected stream, or `null` for `AnchorChainBroken` or a `MalformedEvent` with an unreadable identifier. |
| `Anchor` | For `RetroactivelyProtected`, the anchor the events are protected since; for `StreamDeleted`/`StreamTruncated`, the anchor whose leaf shows the highest anchored version. |
| `AnchorChain` | For `AnchorChainBroken`, the `AnchorChainVerificationResult` that failed. |
| `FirstVersion` | The first version the finding concerns, or for a deleted/truncated stream the lowest missing one. `null` for `AnchorChainBroken` or a `MalformedEvent` with an unreadable version. |
| `HeadVersion` | The stream's current head version, or `0` when no event is left; `null` for `AnchorChainBroken` and `MalformedEvent`. |
| `Kind` | `CompletenessFindingKind`: `Unanchored`, `StreamDeleted`, `StreamTruncated`, `RetroactivelyProtected`, `Unsealed`, `MalformedEvent` or `AnchorChainBroken`. |
| `LastVersion` | The last version the finding concerns, or for a deleted/truncated stream the highest anchored version. `null` for `AnchorChainBroken` or a `MalformedEvent` with an unreadable version. |

### Repairing Derived Data

If a read model is reported as `Differs` or `Missing`, or a checkpoint is not consistent, a
[rebuild](event-store.md#rebuilding-read-models-and-checkpoints) with `IDerivedDataRebuilder<TAggregate>.RebuildAsync`
restores them from the events. It leaves events, hash chains and anchors unchanged.

A difference can be a harmless result of a changed `Execute`, but also a sign of tampering, and the rebuild replaces the
differing data. Proceed in this order:

1. Verify the stream. The rebuild does not check the chain itself, so it would also replay manipulated events.
2. Find the cause of the difference, and keep a copy of the affected documents if it is unclear.
3. Rebuild the aggregate and run `VerifyDerivedDataAsync` again.

The same applies to [`RebuildAllAsync`](event-store.md#rebuilding-all-aggregates), which replaces the derived data of all
streams. Verify them before you start it.

After a rebuild of a stream with an intact chain, the derived data is consistent, also if personal data was erased. The
exception is an `Execute` that [assigns `CreatedUtc`](event-store.md#aggregates): `CreationTimeConsistent` can then be
`false`, and values that other events derive from `CreatedUtc` can be reported as differing. Both can also occur after
ordinary appends.

### Verification-Only Hosts

`IntegrityVerificationBuilder.WithCollectionPrefix` uses the local anchoring prefix (default `Integrity`)
and must match it when both services run together. `WithRevocationGracePeriod` falls back to local
anchoring options. A separate verifier defaults to 24 hours. If the writer uses a different grace period,
pass that duration to `WithRevocationGracePeriod` in the audit process too.

Local RFC 3161 authorities contribute their roots and policy automatically. For custom authorities or
separate hosts, configure `WithTimestampAuthorityTrust`. An explicit entry replaces both `TrustedRoots`
and `PolicyId` for that name. Omitting the policy accepts any policy. New stamps must pass both the
authority's checks and effective verification trust. During rotation, add the new root in
`WithRfc3161TimestampAuthority` and every explicit `WithTimestampAuthorityTrust` entry for that
authority, including those in verification-only containers. Keep older roots needed for historical
tokens alongside the new root in both inherited and explicit trust settings.

This example matches the [anchoring host](#anchoring) by setting the same 48-hour grace period,
trusted root (`tsa-root.cer`) and policy.

```csharp
using Chaos.Mongo;
using Chaos.Mongo.EventStore;
using System.Security.Cryptography.X509Certificates;

services.AddMongo(auditConnectionString, "myDatabase")
    .WithEventStore<DocumentAggregate>(eventStore => eventStore
        .WithEvent<DocumentShared>("DocumentShared", e => e
            .WithPersonalData(x => x.RecipientEmail)
            .WithPersonalData(x => x.Recipient.Name))
        .WithEvent<DocumentArchived>("DocumentArchived")
        .WithCollectionPrefix("Documents")
        .WithIntegrityProtection(p => p
            .WithSealingChunkSize(1000)
            .WithoutSealingSweep()))
    .WithIntegrityVerification(verification => verification
        .WithTimestampAuthorityTrust("qualified-tsa", trust =>
        {
            trust.TrustedRoots.Add(X509CertificateLoader.LoadCertificateFromFile("tsa-root.cer"));
            trust.PolicyId = "1.2.3.4.5";
        })
        .WithRevocationGracePeriod(TimeSpan.FromHours(48)));
```

A read-only container disables the sealing sweep with `WithoutSealingSweep()`; `GetSealingStatusAsync` still reports the progress of the sweep elsewhere. When it uses anchor collections with a prefix other than the default, `WithCollectionPrefix` names them; in a container that also anchors, the prefix must match the anchoring configuration.

Only CRLs whose issuer certificates are in the stored chain can be verified. An indirect issuer can leave confirmation pending. An unconfirmed token can still be valid evidence.

## Erasing Personal Data

`IPersonalDataEraser<TAggregate>.ErasePersonalDataAsync` takes a nonempty aggregate ID and an
`ErasureRequest`. Use an external ticket as `Reference`. `Versions` selects events and `Paths` selects
recorded dotted BSON paths. Pass `null` for all versions or all paths. The result lists only newly erased
paths grouped by `Version` in `PersonalDataErasureEntry.Paths`. A valid selection with nothing left
returns an empty list based on what selection observed, without a write, rebuild or concurrent-append check.

```csharp
using Chaos.Mongo.EventStore.Integrity;
using Microsoft.Extensions.DependencyInjection;

using var scope = erasureServices.CreateScope();
var eraser = scope.ServiceProvider.GetRequiredService<IPersonalDataEraser<DocumentAggregate>>();
await eraser.ErasePersonalDataAsync(documentId, new ErasureRequest("GDPR-2026-0042", versions: [3], paths: ["RecipientEmail"]));
```

In one transaction, erasure sets the selected values to `null`, removes their salts, appends a `PersonalDataErased<TAggregate>` event that records them and the reference, and rebuilds the read model and the affected checkpoints by replay. The chain and every anchor stay verifiable, and verification distinguishes recorded erasures from values nulled without a record. The reference must not contain personal data itself.

**Replay contract.** Event `Execute` implementations must handle `null` in marked members.
With checkpointing enabled, replay starts from the latest checkpoint before the first affected version if one exists.
Otherwise it starts with a new aggregate and the read model's `CreatedUtc`. `Execute` must not derive `CreatedUtc` from
personal data: the read model or an earlier checkpoint can already contain the date, so the erasure cannot reliably
remove it. Fields maintained outside `Execute` can lose their current values or revert to values
stored in the starting checkpoint. Handle personal data outside the selected event paths separately, including any
copies in independently maintained fields.

When the selection includes new erasures, the eraser rebuilds existing checkpoints at or above the earliest matching
event, even with checkpointing disabled. If the read model is missing, the erasure fails;
[rebuild](event-store.md#rebuilding-read-models-and-checkpoints) it first. Previously erased matches still count toward
this boundary. If the replay leaves the read model unchanged, the eraser briefly writes its elements in another order
inside the transaction, so a validator on the collection that checks their order makes the erasure fail. A whole-stream
write rejects appends since selection. A concurrent change to selected salts can also abort the write. The
observational event stores `Reference` and `Entries` with `PersonalDataErased<TAggregate>.Discriminator` set to
`Chaos.Mongo.EventStore.PersonalDataErased`.

- **Event streams** returned by `GetEventStreamAsync` contain the `PersonalDataErased<TAggregate>` event; it is observational and changes no state. Only the eraser appends it: `AppendEventsAsync` rejects one created elsewhere, so no erasure record can be forged through the event store. The guard applies to every event store, protected or not, so tooling that copies or migrates streams containing a past erasure must write their documents directly instead of appending them.
- Mapping a data subject to its streams, and erasing from backups, outbox messages, external blobs and logs, remain the application's responsibility.

## MongoDB Roles

Combine the permissions for the jobs each process runs. Use the store prefix for events, read models,
checkpoints and sealing state. The independent anchor prefix defaults to `Integrity`. For anchoring index setup, grant the
[configurator](#storage-and-deployment) `createIndex` on the anchor and leaf collections, plus
`listIndexes` and `dropIndex` to reconcile conflicts. Keep these privileges separate from the
runtime roles below.

| Role | Permissions |
|---|---|
| Application | [Core permissions and index setup](event-store.md#mongodb-roles). Sealed streams need only `find` and `insert` on events. Add sweep permissions when hosting it. |
| Retroactive sealing | `find` and temporary `update` on events, `find`, `insert` and `update` on `{prefix}_IntegrityState`, and `find`, `insert`, `update` and `remove` on `MongoOptions.LockCollectionName` (default `_locks`). |
| Anchoring | Database `find` and `changeStream`. Grant `insert`, `update` and `remove` on `{Prefix}Anchors` and `MongoOptions.LockCollectionName` (default `_locks`), `insert` and `remove` on `{Prefix}AnchorLeaves`, `insert` and `update` on `{Prefix}ChangeStreamState`, and `insert` on both evidence collections. Disable the sweep or add its permissions too. |
| Erasure | Core application permissions plus `update` on events. Grant `find` and `update` on `CheckpointCollectionName` even when checkpointing is disabled. Every erasure that writes queries this collection. Only rewriting affected historical checkpoints uses `update`. |
| Verification | `find` on the events, read-model and checkpoint collections, on `{prefix}_IntegrityState`, which `GetSealingStatusAsync` reads, and on `{Prefix}Anchors`, `{Prefix}AnchorLeaves`, `{Prefix}AnchorEvidence` and `{Prefix}AnchorEvidenceChunks`. |

Use `MongoEventStoreOptions<TAggregate>.CheckpointCollectionName` (default `{prefix}_Checkpoints`).
The eraser targets only that collection. Configure it for the historical data and handle any checkpoints
retained under other names separately.

MongoDB cannot restrict `update` to unsealed events. Even with `WithoutSealingSweep()`, inline sealing on
append can require `update`. Grant it temporarily or delay restricted appends until sealing finishes.

1. Enable protection and drain or upgrade all unprotected writers.
2. Run a full sealing pass. Check `GetSealingStatusAsync` for a `PassStartedUtc` after the last
   unprotected write. Resuming an earlier pass can miss changes behind its cursor.
3. Resolve logged failures. A pass can finish despite skipped streams or unreadable aggregate IDs.
   Both count toward `StreamsFailed`. Investigate `Unsealed` and `MalformedEvent` findings and the
   [malformed candidate counter](#metrics), then wait for a clean pass.
4. Revoke temporary event `update` only when `IsCompleteWithoutFailures` is true for that final pass.

Erasure permanently needs `update` on the events collection and on any historical checkpoint collection it rewrites. Run it in a separate process or tool, or a separate dependency-injection container with its own connection and credentials, so the application role keeps insert and find only. Register that container's event stores with `WithIntegrityProtection(protection => protection.WithoutSealingSweep())`; otherwise its sweep fails for lack of permissions and logs errors.

## Exception Handling

| Stage | Exception | Cause and response |
|---|---|---|
| Event registration | `ArgumentException` | Use a member path for personal data. |
| Event registration | `InvalidOperationException` | Protected types must have distinct simple names. Correct overlapping, unmapped, non-nullable or unsupported marks and incompatible class maps. |
| Builder configuration | `ArgumentOutOfRangeException` | Check chunk size, intervals, thresholds and token and leaf limits. |
| Builder configuration | `ArgumentException` | Duplicate RFC 3161 names or explicit trust entries, blank names or prefixes, or empty trusted roots. |
| Module registration | `InvalidOperationException` | Configure anchoring and verification at most once each. Match prefixes, provide authorities, keep the token minimum within the authority count and the confirmation threshold above the grace period. |
| Anchoring service resolution | `ArgumentException` | Duplicate names involving custom authorities, invalid policy OID or a URI other than absolute HTTP(S). |
| Anchoring service resolution | `ArgumentOutOfRangeException` | Invalid RFC 3161 timeout, clock skew or response size. |
| Anchoring service resolution | `ArgumentNullException` / `InvalidOperationException` | Null `HttpClientFactory` / factory returns null, respectively. |
| Timestamping or CRL retrieval | `TimestampAuthorityException` | A `MongoEventStoreException` with `AuthorityName`. Inspect the provider failure and retry diagnostics. |
| Verification | `ArgumentException` | A trusted head needs a positive sequence and a 32-byte digest. |
| Verification | `ArgumentOutOfRangeException` | `VerifyEventAnchorAsync` requires version 1 or higher. |
| Completeness | `InvalidOperationException` | Configure anchoring or verification first. |
| Erasure or timestamp inputs | `ArgumentException` | Blank reference or path, empty selector collection or aggregate ID, or non-UTC time for `TimestampToken` or `RevocationLists`. |
| Erasure | `ArgumentNullException` | Supply a non-null request. |
| Erasure | `InvalidOperationException` | Protection disabled. DI omits the eraser for such stores. |
| Sealing or erasure | `MongoConcurrencyException` | Concurrent sealing, changed salt or concurrent whole-stream append. Recheck the selection before retrying. |

Investigate `MongoEventStoreException` by operation:

- **Append or sealing.** More than one chunk of consecutive unsealed predecessors requires the sweep.
  Check missing predecessors, malformed integrity data, missing or non-string `AggregateType` at version 1
  and, when personal data is marked, missing or unregistered discriminators. Sweep retry exhaustion
  is logged and counted in `StreamsFailed` internally.
- **Selection.** A whole stream with no events, a missing requested version, an explicit version without
  recorded personal data or a path absent from every selected event is an error.
- **Erasure and rebuild.** Investigate unsealed events, malformed or unsupported commitments, mismatched
  values, a retained value without its salt, and a replay ending at the wrong version or revision, or a checkpoint that replay cannot reconstruct. See also
  [core exceptions](event-store.md#exception-handling).
