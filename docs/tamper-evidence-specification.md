# Tamper Evidence Specification

**Format version 1.** Status: stable. A change to anything this document defines needs a new format version; verifiers keep accepting version 1.

This document defines, at byte level, the evidence that `Chaos.Mongo.EventStore` stores for tamper-evident event streams, so it can be verified without Chaos.Mongo and without .NET: with any BSON library, or the raw bytes, plus OpenSSL. The [reference verifier](../tools/tamper-evidence-verifier/verify.py) implements it in Python with the standard library only, and the [test vectors](../spec/tamper-evidence/v1) pin its results.

## Table of Contents

- [Notation](#notation)
- [Event Documents](#event-documents)
- [Canonical Form](#canonical-form)
- [Personal Data Commitments](#personal-data-commitments)
- [Chain Rule](#chain-rule)
- [Verifying a Stream](#verifying-a-stream)
- [Anchors](#anchors)
- [Evidence Store](#evidence-store)
- [Timestamp Tokens](#timestamp-tokens)
- [Revocation](#revocation)
- [Verifying Independently](#verifying-independently)
- [Limitations](#limitations)

## Notation

- `‖` concatenates byte strings. `SHA-256(x)` is the 32-byte SHA-256 digest of `x`.
- `int32be(n)` and `int64be(n)` are big-endian two's complement integers of 4 and 8 bytes.
- `utf8(s)` is the UTF-8 encoding of a string without terminator.
- `uuid(id)` is the 16 bytes of a UUID in RFC 9562 order: the bytes of BSON binary subtype `0x04`.
- BSON follows the [BSON specification 1.1](https://bsonspec.org/spec.html). "Raw bytes" are the bytes as stored, never decoded and re-encoded: re-encoding can change types, for example `int64` to `int32`.
- Element names are the names written by Chaos.Mongo. In Chaos.Mongo 1.0 and later, `AggregateId`, `AggregateType`, and `Version` are pinned by the event store's own class map and no longer vary with a naming convention registered for the event types. A consumer class map registered first can still supply different names for new documents. A verifier must still be told the stored names (`--element-name`) for a stream written by a release before this pin existed, or for one whose class map was registered by the consumer, before the event store's own, under different names for these members. The discriminator `_t` is unaffected either way: it is controlled by the discriminator element name/convention, a separate mechanism from the element-naming convention this note and `--element-name` address. All other names written by Chaos.Mongo are fixed. Element names of consumer events follow the consumer's class maps and play no role here except for personal-data paths.
- Where a type is listed for an element, the element must have exactly that type; readers must not convert types, so every verifier reads the same data. Binary subtype `0x02`, the old binary subtype, is not subtype `0x00`: an element of subtype `0x02` where `0x00` is listed is malformed, even when its inner length matches.
- A value is *readable* when a string, JavaScript code or symbol is terminated and valid UTF-8, the strings of a regular expression are valid UTF-8, JavaScript code with a scope has a readable scope document, a boolean is `0x00` or `0x01`, a binary of subtype `0x03` or `0x04` is 16 bytes long and a binary of subtype `0x02` has an inner length that matches. A DBPointer (`0x0C`), deprecated but still stored by MongoDB, is never readable, and a verifier cannot even skip over it: wherever a verifier walks the elements of a document or array, as it does for an event's top-level names, for the documents a personal-data path descends into and for the arrays it reads, a DBPointer among them makes that document or array unreadable. A document is readable when every element name and value in it and in its embedded documents and arrays, at any depth, is readable and no element name repeats in it or in an embedded document. `_integrity` and the documents of the anchor and evidence collections must be readable as a whole; elsewhere only the values a verifier reads must be, as stated where they are read. Readability does not limit dates, but a date a verifier reads from an anchor or its timestamp entries must lie within the years 1 to 9999, from −62135596800000 to 253402300800000 milliseconds since the Unix epoch, the last of which reads as the latest representable time, or the anchor is malformed.
- Element names of arrays are ignored, as MongoDB and its drivers ignore them: they are neither decoded nor compared.
- *MongoDB order* is the order of an ascending MongoDB sort on an element: a missing element, `null` and an empty array first, then numbers by value (int32, int64, double and decimal128 alike, NaN first), then every other type; a non-empty array sorts by its smallest element. Other types are not ordered among themselves here, although MongoDB orders them by type and value: where documents with such values meet, only the broken version is defined, not the failure reported for it. Elements that sort alike keep their stored order. Within an array, a nested array counts as an array.
- *Selected by a query* follows MongoDB's matching: an element selects a document when it equals the queried value or is an array that holds it, and a range condition such as "at least 1" holds when the element or an item of its array is a number in the range. A document selected through an array then fails to read with the element's exact type. Element names are compared as bytes.

## Event Documents

Each event is one document of the events collection, `{prefix}_Events`. The elements this specification relies on:

| Element | Type | Meaning |
|---|---|---|
| `_id` | binary `0x04` | The event identifier. |
| `_t` | string, or array of strings | The discriminator; for a class hierarchy, the last element is the concrete one. |
| `AggregateId` | binary `0x04` | The stream. |
| `AggregateType` | string | The aggregate type name when the event was written. |
| `Version` | int64 | The position in the stream, contiguous from 1. Readers accept int32, int64 and integral doubles within the int64 range; other types, including decimal128 and strings, are no versions. |
| `CreatedUtc` | date | The caller can supply this time. The store fills it at append if unset. It does not prove creation time. |
| `_integrity` | document | The integrity data of a sealed event. |

`_integrity` holds the following elements; their order does not matter, because the hash input excludes the element:

| Element | Type | Meaning |
|---|---|---|
| `FormatVersion` | int32 | `1`. |
| `Algorithm` | string | `"SHA-256"`. |
| `PreviousHash` | binary `0x00`, 32 bytes | The predecessor's hash, or the genesis value for version 1. |
| `Hash` | binary `0x00`, 32 bytes | The event's chain hash. |
| `SealMode` | string | `"Append"` when the event was sealed while it was appended, `"Retroactive"` when it was stored without integrity data first and sealed later. |
| `PersonalData` | array of documents, optional | The commitments to personal data values, in recorded order; absent when none is recorded. |

Each `PersonalData` entry holds `Path` (string, a dotted element path), `Salt` (binary `0x00`, 32 bytes; absent once the value is erased) and `Commitment` (binary `0x00`, 32 bytes). Readers ignore unknown elements of `_integrity` and of its entries, as long as `_integrity` is readable.

Every listed element must have exactly the listed type: `FormatVersion` an int32, not an int64 or a double; binary elements subtype `0x00`; `SealMode` the string `"Append"` or `"Retroactive"` exactly, not a number. An erased `Salt` is absent; a `null` or otherwise typed `Salt` makes the integrity data malformed, and so does an `_integrity` document that is not readable (see [Notation](#notation)), for example because it or one of its entries repeats an element name or holds a string that is not valid UTF-8, also in an unknown element.

`_integrity` is the last element of an appended event. A retroactively sealed event gets it appended by `$set` on a document without it, which leaves every other byte unchanged.

## Canonical Form

The canonical form of an event is computed from its raw bytes:

1. Remove the first top-level element named `_integrity`: cut its bytes (type byte, name, value) and decrease the document's length prefix by their number.
2. When `PersonalData` is present, replace the value of every recorded path by binary subtype `0x00` holding the entry's 32-byte `Commitment`. The element keeps its name and its position; its type byte becomes `0x05`. The length prefixes of the enclosing documents are corrected. No other byte changes.

A path is resolved segment by segment: each segment addresses the first element of that name in the current document, elements whose names contain a dot are never addressed, and every segment but the last must address an embedded document (type `0x03`). Arrays are not traversed. A recorded path that does not resolve makes the event malformed, and so does an element name that is not valid UTF-8, or a DBPointer, in an embedded document a path descends into.

## Personal Data Commitments

For a recorded path whose element has BSON type `t` and value bytes `v` (the bytes after the element name, for example the length prefix, characters and terminator of a string, or an embedded document as a whole):

```text
Commitment = SHA-256(Salt ‖ t ‖ v)
```

`t` is one byte, so a value whose type changes while its bytes stay the same no longer matches. A `null` value has no value bytes. The recorded paths are bound into the chain hash:

```text
Binding = utf8("Chaos.Mongo.EventStore/integrity/personal-data/v1") ‖ utf8(path₁) ‖ 0x00 ‖ … ‖ utf8(pathₙ) ‖ 0x00
```

in recorded order. Without the binding, the canonical form of an event would equal a document that genuinely stores a commitment's bytes in place of a value.

Erasure sets a recorded value to BSON `null` and removes its salt; the commitment stays, so the canonical form and the chain hash are unchanged.

**Sealing rule for producers.** A value can only be erased when its event was sealed with a commitment to it: the chain hash of an event sealed without one covers the value itself, so setting it to `null` later breaks the chain. A producer therefore seals an event only when it knows which of its values are personal data. Chaos.Mongo resolves them from the type the event's discriminator names. When an aggregate has personal data marked and a stored event's discriminator is missing or names no registered event type, retroactive sealing seals neither that event nor any event after it, and appending to the stream fails, until the event type is registered again or a missing discriminator is restored. Events before it that would be sealed in the same step stay unsealed as well. An aggregate without marked personal data seals such an event, because there is nothing to commit to. A verifier cannot tell that a sealed event should have had commitments, so this is a rule for producers, not a check.

## Chain Rule

```text
Genesis = SHA-256(utf8("Chaos.Mongo.EventStore/integrity/genesis/v1") ‖ utf8(AggregateType of version 1) ‖ 0x00 ‖ uuid(AggregateId))
Hash    = SHA-256(Canonical ‖ Binding ‖ PreviousHash ‖ Mode)
```

- `AggregateType` is read from the stored version-1 document, so renaming an aggregate class does not change the genesis value.
- `Binding` is present only when `PersonalData` is present.
- `Mode` is one byte: `0x01` for `Append`, `0x02` for `Retroactive`. Changing a stored `SealMode` therefore breaks the hash, and anchored heads authenticate the mode of every earlier event.
- The input is unambiguous: the canonical form is self-delimiting through its length prefix, `Binding` starts with its tag, and `PreviousHash` and `Mode` have fixed lengths.

## Verifying a Stream

Read the stream's events, the documents an `AggregateId` query for the stream selects, in MongoDB order of `Version`, and keep the expected previous hash, starting at the genesis value. A document whose `Version` is missing or not a version therefore breaks the stream at version 1 when it sorts before the numbers, and after the last readable version otherwise. For each expected version, in this order, the first failing check breaks the stream at that version:

| Failure | Check |
|---|---|
| `MalformedIntegrity` | Every top-level element name of the next event is valid UTF-8, and no top-level element is a DBPointer. |
| `VersionGap` | The next event has the expected version. |
| `MissingAggregateType` | Version 1 stores `AggregateType` as a string of valid UTF-8. |
| `NotSealed` | The event has `_integrity`. |
| `MalformedIntegrity` | `_integrity` is a document with every required element of its exact type and a defined seal mode, and `PersonalData`, if present, is an array of entries of their exact types. |
| `UnsupportedFormat` | `FormatVersion` is 1 and `Algorithm` is `"SHA-256"`. |
| `PreviousHashMismatch` | `PreviousHash` equals the expected previous hash. |
| `MalformedIntegrity` | `PersonalData`, if present, is well formed: 32-byte commitments and salts, distinct non-empty paths none of which is a prefix of another followed by a dot, each resolving in the document, see [Canonical Form](#canonical-form). |
| `HashMismatch` | The recomputed chain hash equals `Hash`. |
| `PersonalDataMismatch` or `ErasedPersonalDataPresent` | Every value with a salt matches its commitment, and every value without a salt is `null`; the first entry in recorded order that fails decides which. |

The verified event's `Hash` becomes the next expected previous hash. A stream is intact when no check fails and it is not empty. A broken stream reports the events verified before the break, with their seal-mode transitions and personal-data statuses; unrecorded erasures are reported only for an intact stream.

**Empty streams.** No events means a broken stream. Earlier anchor comparison failures take precedence:
a surviving completed leaf covering a missing version can yield `AnchoredVersionMissing`. Otherwise
report `EmptyStream`. With no remaining evidence the verifier cannot distinguish a nonexistent
aggregate from complete deletion. A wrong identifier or field name cannot yield an intact empty stream.

**Erasure records.** The erasure event has the discriminator `Chaos.Mongo.EventStore.PersonalDataErased` and holds `Reference` (string) and `Entries`, an array of `{ Version, Paths }`. Its records are trusted once its own hash verified, and only for versions below its own. They are read as the library reads them: `Entries` must be a readable value, and so must every item of it; an entry that is not a document is skipped; its `Version` is read first and must be a readable value; and only an entry with a version below the erasure event's has its `Paths` read, which must be a readable value, as must its items. Looking up `Version` or `Paths` walks the entry's elements before it, so a DBPointer among them makes the event malformed too. Of a discriminator array, only the last item is read and must be a readable value; the others are only skipped over, so only a DBPointer among them makes the event malformed. A recorded value without a salt is *erased with a record* when a later erasure event lists its version and path, and *erased without a record* otherwise. Unrecorded erasures do not break the chain; they are reported.

**Seal-mode transitions.** A version whose seal mode is `Retroactive` while its predecessor's is `Append` is reported as an informational finding. It is either a legitimate gap in protection or a suffix re-sealed after tampering; only anchors tell them apart.

**Truncation and rewrites.** A consistent chain does not reveal deleted newest events or a deleted stream. The verified events are compared with the stream's leaves: the leaf documents that queries for the stream's `AggregateType` and `AggregateId` and for a `Version` of at least 1 select. A leaf that cannot be read, or that belongs to a committed anchor (one with `Sequence`) that cannot be read, breaks the stream at its `Version`, or at version 1 when that is not an integer (`AnchoredLeafInvalid`). Leaves of missing or uncommitted anchors are ignored: they may belong to discarded attempts. The leaves of completed anchors with the leaf's sequence number are compared in anchor sequence order: a leaf whose inclusion proof does not lead to its anchor's root breaks the stream at the leaf's version (`AnchoredLeafInvalid`); an anchored version that no longer exists breaks it at the first missing version (`AnchoredVersionMissing`); an anchored version whose stored hash differs from the leaf's breaks it at that version (`AnchoredHashMismatch`). Report the lowest broken version. On a tie, an unreadable leaf or unreadable committed anchor takes precedence over findings from readable leaves, regardless of anchor order. Among readable leaves, keep the first finding in anchor sequence order. When the chain itself breaks, only leaves below the break are compared, and an earlier finding replaces the chain's, so a re-sealed prefix shows at its anchored version. A deleted stream whose leaves were deleted with it has no leaves to compare with; a surviving anchor with missing leaves fails the Merkle-root check. Removing the newest anchors too can leave an intact chain unless a retained trusted head covers the missing sequence. Readable leaves are bound to the anchors only by recomputing the anchor roots, so stream verification is complete only together with verifying the chain of anchors. A value the verifier reads from a verified event that is not readable, such as the discriminator or, when it is an array, its last item, an erasure event's `Entries` or one of its items, or the version or paths of an erasure record it uses, breaks the stream as `MalformedIntegrity` at that event, which is then not counted as verified.

`comparedLeafCount` counts attempts after excluding leaves at or beyond the first broken version found during the event-chain scan.
A positive count can accompany `AnchoredLeafInvalid`, `AnchoredVersionMissing` or `AnchoredHashMismatch`.
Check `intact` (`IsIntact` in .NET) for the verdict. For an otherwise intact nonempty stream with anchor
checks enabled, zero comparisons and a leaf under another type for this aggregate ID cause
`AggregateTypeMismatch` at version 1. That presence check never widens the comparison across types.

## Anchors

An anchor timestamps a Merkle tree over the heads of the streams that changed since the previous anchor. It is stored in the `IntegrityAnchors` collection, its leaves in `IntegrityAnchorLeaves`.

**Leaves.** A leaf is a stream head:

```text
Leaf = int32be(len(utf8(AggregateType))) ‖ utf8(AggregateType) ‖ uuid(AggregateId) ‖ int64be(Version) ‖ Hash
```

`AggregateType` is the aggregate type name configured when the head was anchored, `Version` the head version and `Hash` its chain hash. Each stream contributes one leaf per anchor, for its highest new version. Leaves are sorted by their bytes in ascending order.

**Merkle tree.** The Merkle Tree Hash of [RFC 9162, section 2.1](https://www.rfc-editor.org/rfc/rfc9162#section-2.1): leaf hashes are `SHA-256(0x00 ‖ Leaf)`, node hashes `SHA-256(0x01 ‖ Left ‖ Right)`, and a tree of `n` leaves splits at the largest power of two smaller than `n`. Inclusion proofs and their verification follow RFC 9162, sections 2.1.3.1 and 2.1.3.2.

**Anchor documents.** A committed anchor holds:

| Element | Type | Meaning |
|---|---|---|
| `_id` | binary `0x04`, 16 bytes | The anchor identifier. |
| `Status` | string | `"AwaitingTimestamp"` or `"Completed"` for a valid committed anchor; `"Preparing"` and `"Discarded"` are readable but invalid there. Only completed anchors are evidence. |
| `Sequence` | int64 (int32 accepted) | The position in the chain of anchors, contiguous from 1. |
| `FormatVersion` | int32 | `1`. |
| `HashAlgorithm` | string | `"SHA-256"`. |
| `PreviousDigest` | binary `0x00`, 32 bytes | The previous anchor's digest; 32 zero bytes for the first anchor. |
| `MerkleRoot` | binary `0x00`, 32 bytes | The root over the leaves. |
| `AnchorDigest` | binary `0x00`, 32 bytes | The digest the timestamp tokens cover. |
| `LeafCount` | int32 | The number of leaves. |
| `PeriodStartUtc`, `PeriodEndUtc`, `OldestCandidateUtc`, `CreatedUtc` | date | Operational times; they play no role in verification. |
| `CompletedUtc` | date or `null`, optional | When the anchor completed. |
| `Timestamps` | array of documents, optional | The timestamp entries, see [Timestamp Tokens](#timestamp-tokens); absent means none. |
| `AuthorityFailures` | array of documents, optional | Failed authority requests: `Authority` (string), `FailureCount` (int32), `LastFailure` (string), `LastFailureUtc` (date). |

Anchors without `Sequence` are attempts that never committed and are ignored.

**Unknown elements.** Readers ignore elements this specification does not list in an anchor document, in the entries of its `Timestamps` and `AuthorityFailures`, and in a leaf document, as long as the document is readable (see [Notation](#notation)). An unknown element that is not readable makes the document unreadable like a listed one does: an anchor document, also through one of its entries, is then malformed (`MalformedAnchor`), and a leaf document cannot be read. An unknown element has no meaning in format version 1 and never changes a verification result. An element that verifiers have to act on therefore still needs a new format version; one they can ignore does not.

**Anchor digest.**

```text
AnchorDigest = SHA-256(int32be(FormatVersion) ‖ int64be(Sequence) ‖ PreviousDigest ‖ MerkleRoot)
```

**Chain of anchors.** In MongoDB order of `Sequence`, the first failing check breaks the chain at that sequence number:

| Failure | Check |
|---|---|
| `MalformedAnchor` | The document is readable and has the elements above with their types, including those of its timestamp entries. |
| `SequenceGap` | The sequence numbers are contiguous from 1. |
| `MalformedAnchor` | The previous anchor is completed: no anchor is created while one awaits its timestamps, so only the newest may await them. The failure names the previous anchor. |
| `MalformedAnchor` | `Status` is `"AwaitingTimestamp"` or `"Completed"`, and `"Completed"` when a trusted head is given and the sequence number is at most the head's; `FormatVersion` is 1, `HashAlgorithm` is `"SHA-256"` and `AnchorDigest` has 32 bytes. |
| `PreviousDigestMismatch` | `PreviousDigest` equals the predecessor's `AnchorDigest`. |
| `AnchorDigestMismatch` | `AnchorDigest` recomputes. |
| `LeafSetMismatch` | The anchor's stored leaves recompute its `MerkleRoot`: exactly `LeafCount` (at least 1) readable leaf documents whose `AnchorId` is the anchor's `_id`, with the indexes 0 to `LeafCount − 1`, the anchor's sequence number and 32-byte hashes. |

A trusted head — the sequence number and digest of an anchor kept outside the database, for example in WORM storage fed by the completion hook — must then be present unchanged (`TrustedHeadMissing`, `TrustedHeadMismatch`). The completion hook only sees completed anchors, so every anchor up to the head must be completed; otherwise setting an anchor back to awaiting its timestamps would hide its leaves from stream verification. Without a trusted head, the newest anchor's status is not authenticated. Recomputing the roots binds the leaves that stream verification compares streams with to the anchor digests, so deleting or changing leaves together with the streams they cover is detected unless the digests are recomputed too. Digests and roots involve no secret: the chain of anchors proves consistency, not authenticity. Timestamp tokens bound when an anchor digest existed, not who built the anchor: anchors after the trusted head, or all anchors without one, may have been rebuilt or appended consistently by someone with write access, who can obtain genuine tokens for them. Detecting rebuilt anchors needs a trusted head or anchors replicated outside the database. Anchor coverage, as the library's completeness check reports it, counts stored completed anchors and has the same limit. The leaf documents of an anchor are those an `AnchorId` query for its `_id` selects.

**Leaf documents.** Each holds `AnchorId` and `AggregateId` (binary `0x04`, 16 bytes), `AnchorSequence` (int64, int32 accepted), `Index` (int32, the zero-based position among the sorted leaves), `AggregateType` (string), `Version` (int64, int32 accepted, at least 1), `Hash` (binary `0x00`) and `Proof` (an array of binary `0x00`, the inclusion proof's hashes); a leaf document that is not readable cannot be read, and unknown elements are ignored as stated above. A leaf counts only when its anchor exists, is completed and has the same sequence number; how unreadable leaves count is defined for the leaf set above and for streams in [Verifying a Stream](#verifying-a-stream).

**Coverage.** An event of version `v` is anchored by the completed anchor with the lowest sequence number that has a leaf for its stream with a version at or above `v`; the chain from `v` to that version links the event to the leaf. First coverage does not establish creation time, including for retroactively sealed events. A valid token from a covering anchor proves existence by that token's time, possibly later than first coverage.

The library's `VerifyEventAnchorAsync` tries later covering anchors only after `NoValidTimestamp`.
A single valid token suffices even if another token was revoked.

- If a later anchor verifies, `Anchor` names it and `DegradedFromAnchor` names the first covering anchor that lacked a valid token.
- If every covering anchor fails with `NoValidTimestamp`, the result returns that failure for the first covering anchor. `DegradedFromAnchor` is null.
- An unreadable selected leaf or committed anchor ends the search with `AnchorDataUnreadable`. Both references are null. Unreadable token evidence instead invalidates that token.
- Any other failure stops the search at the failing anchor. If the search had already skipped an anchor with no valid token, `DegradedFromAnchor` identifies the first one skipped.

The reference verifier's `check` command grants the same tolerance for its production anchor verification, not only its vector fixtures: a leaf/anchor pair whose only failure is that every one of its timestamps is invalid no longer fails the overall result when a later leaf selected in the same run for the same stream, with a version at least as high, is itself verified; the later, accepted report then names the earlier anchor it degraded from (`degradedFrom`). A pair that fails for any other reason, such as a digest mismatch or an invalid inclusion proof, still fails regardless of what a later anchor reports.

## Evidence Store

Timestamp tokens, certificates and CRLs are stored once per distinct content in `IntegrityAnchorEvidence`, keyed by their SHA-256:

- An item of at most 4,194,304 bytes is stored inline: `{ _id: SHA-256(item), Length: int32, Data: binary 0x00 }`.
- A larger item is split into chunks of 4,194,304 bytes, the last one shorter: `{ _id: SHA-256(item), Length: int32, ChunkCount: int32 }`, with one document per chunk in `IntegrityAnchorEvidenceChunks`: `{ _id: { Hash: SHA-256(item), Index: int32 }, Data: binary 0x00 }`.

The `_id` of an item and the `Hash` of a chunk identifier are binary `0x00`; a chunk identifier holds exactly `Hash` and `Index`, in this order. `Length`, `ChunkCount` and `Index` are int32; an int64 or integral double in the int32 range is accepted, any other type or value makes the item malformed, as does `Data` of another type or subtype, old binary `0x02` included, and an item or chunk document that is not readable. A document without `Data` is chunked: it must be longer than one chunk and have exactly as many chunks as its length needs, `ChunkCount = ⌈Length / 4,194,304⌉`, so a tampered count cannot make reading unbounded. An item is the concatenation of its chunks in index order; its length and SHA-256 must match. Missing, malformed or mismatching evidence makes the token that references it invalid.

## Timestamp Tokens

Each entry of an anchor's `Timestamps` references one RFC 3161 token by hash:

| Element | Type | Meaning |
|---|---|---|
| `Authority` | string | The authority name. |
| `TokenHash` | binary `0x00` | The token: a DER `TimeStampToken`, CMS `SignedData` over a `TSTInfo`. |
| `CertificateChainHashes` | array of binary `0x00` | The DER certificates from the signing certificate to the root, in order. |
| `CertificateRevocationListHashes` | array of binary `0x00` | The CRLs captured at stamping time. They must resolve like every referenced item; their content plays no role in verification. |
| `TimestampUtc` | date | The token's `genTime`, truncated to milliseconds. |
| `ObtainedUtc` | date | When the token was obtained; it plays no role in verification. |
| `RevocationStatus` | string | `"Unconfirmed"`, `"Confirmed"`, `"Revoked"` or `"NoRevocationSource"`, as last recorded. Verifiers recompute it and check it for consistency, see [Revocation](#revocation). |
| `ConfirmingRevocationListHashes` | array of binary `0x00`, optional | The CRLs that confirm the chain's revocation status, see [Revocation](#revocation); absent means none. |
| `RevocationStatusUtc`, `ConfirmationNotBeforeUtc` | date or `null`, optional | Operational times. |
| `ConfirmationFailureCount` | int32, optional | Failed confirmation attempts; when positive, `LastConfirmationFailure` (string) and `LastConfirmationFailureUtc` (date) are present. |

Unknown elements of an entry are ignored, see [Anchors](#anchors).

A token is valid evidence for an anchor when:

1. Its message imprint names `hashAlgorithm` id-sha256, with absent or `NULL` parameters, and a `hashedMessage` equal to the `AnchorDigest` itself (the digest is not hashed again), and its signature and signing-certificate attribute (`ESSCertID` or `ESSCertIDv2`) verify.
2. It is DER-encoded: tags and definite lengths in their shortest form, with tag numbers of 31 and more, up to 2³¹ − 1, in the high-tag-number form, and no universal type but `SEQUENCE` and `SET` in constructed form, and no constructed value nested at a depth of 64 or more, counting the outermost value as depth 0; this holds for the token and, separately, for the `TSTInfo`.
3. Its signed content is exactly one `TSTInfo`, it has exactly one signer, and it carries no countersignature: no unsigned attribute of type countersignature (1.2.840.113549.1.9.6), whatever values it holds.
4. The signing certificate's extended key usage extension is critical and contains only `id-kp-timeStamping`, its key usage, if present, permits `digitalSignature` or `nonRepudiation` and nothing else, and it carries no extension twice.
5. A `tsa` name in the token corresponds to a subject name of the signing certificate.
6. MD2, MD4, MD5 and SHA-1 are rejected for its digest and signature algorithms, and an RSA signing key (`rsaEncryption`) has at least 2048 bits and an ECDSA key at least 256; a key with the RSASSA-PSS identifier counts as an RSA key whose size cannot be determined, so it is rejected, and other key types are not size-checked.
7. When a policy is required for the authority, it is issued under that policy.
8. Its `genTime`, truncated to milliseconds, equals `TimestampUtc`.
9. The stored chain, which starts with the signing certificate, names each next certificate's subject as its issuer and ends with a self-issued root, passes two independent checks against a chain built from the stored certificates at `genTime`. Names are linked when they have the same relative distinguished names in order, each with the same attribute types in order, and equal values: a value of type `PrintableString`, `UTF8String`, `IA5String`, `TeletexString` (read as ISO 8859-1) or `BMPString` is compared as text, ignoring the case of ASCII letters, any other value by its encoding.
   - **Check A — the chain remains genuinely trusted today.** The built chain begins, in order, with exactly the stored chain's signing certificate and every intermediate; what it reaches after that prefix is free to vary, including in length, so a token whose chain now reaches a trusted root by another path, for example through a cross-signed bridging certificate, still verifies even though the stored chain's own root is no longer configured as trusted. This alone does not prove the recorded prefix was the only candidate available at each position: when two certificates genuinely share both subject name and key pair, a signature that validates against one validates identically against the other. For each recorded intermediate position, no other simple path from the signer to a trusted root — built from the token's own embedded certificates, the stored chain's other certificates and the configured trusted roots, following only edges of direct cryptographic issuer adjacency (matching names and a verified signature, never a chain-validation call, so no constraint propagated along a complete path is missed) — may itself fully validate as a complete, independent path. Any single one that does proves the recorded position was not unique, and the token is rejected even though the stored prefix matched. The token's embedded certificates are not covered by its signature, so they can include any number of counterfeits, for example a group of same-name, same-key certificates that all issue one another, whose simple paths grow factorially. The search therefore first keeps only the candidates that can reach a configured trusted root at all, found by a backward search from the trusted roots over the same adjacency; a counterfeit never joins it, since issuing into a genuine chain takes a key its author does not hold. The search is also bounded and fails closed: once it has examined more than 64 candidate paths, or made more than 4096 adjacency tests while walking them, the position counts as not unique and the token is rejected. Real tokens stay far below both bounds.
   - **Check B — the stored chain's own recorded root is independently genuine.** Independently of Check A, the stored chain's final certificate must be byte-identical to a configured trusted root, or carry a self-signature that verifies under its own key by the same direct signature check; chain validation never verifies its trust anchor's own signature, so a root whose signature alone was corrupted, keeping its subject and key, would otherwise pass. A configured root is accepted as configured, so a trusted root whose self-signature uses a digest the direct check rejects, such as SHA-1, keeps working. A chain built in isolation from only the stored chain's own certificates, trusting only its own final certificate, must then reproduce the stored chain exactly, in order. This catches a corrupted or substituted stored root that Check A alone would not: when two roots are configured and the signer is genuinely issued by one, but the stored chain records the other as its final certificate, Check A's search simply finds the real path through the first, while Check B fails to reproduce the stored chain from its own certificates alone — even when the substituted root shares the genuine root's subject name.
   - **Link policy — every certificate of both paths is issued under an accepted algorithm and key.** On the path that satisfies Check A and on the stored chain Check B validates, every certificate but the last is issued by the next one under the policy that holds for tokens and CRLs. Its signature algorithm is RSA with PKCS #1 v1.5 padding (parameters `NULL` or absent) or ECDSA (no parameters), each with SHA-256, SHA-384 or SHA-512, or RSASSA-PSS with an explicit SHA-2 hash, MGF1 with the same hash, a salt as long as the hash and the default trailer, in this order; the signature value has no unused bits; and the issuer's key is an RSA key (`rsaEncryption`) of at least 2048 bits or an ECDSA key of at least 256 bits. MD2, MD4, MD5 and SHA-1 are thereby rejected for every certificate signature on a path, and so is an issuer key with the RSASSA-PSS identifier or of another type, as for the signing key in item 6. The last certificate's own signature is not part of this rule: on the built path it is a configured trusted root, accepted as configured, and for the stored chain Check B decides, so a trusted root whose self-signature uses SHA-1 keeps working. Its key is covered, because it issues the certificate before it. A verifier applies this rule itself and does not leave it to its X.509 implementation, whose accepted algorithms and key sizes differ between platforms and versions. When several paths begin with the stored prefix, any one of them whose links all follow this rule satisfies Check A; a path with a link outside it does not count, and does not make the token invalid while another path satisfies the check (see [Limitations](#limitations) for verifiers that see only one path).
10. The chain's CRL distribution points are well formed, and a certificate that names distribution points names one with an HTTP or HTTPS location that covers all reasons, see [Revocation](#revocation).
11. Every referenced evidence item resolves: the token, the stored chain, the stamping-time CRLs and the confirming CRLs.
12. The stored revocation status must be consistent with the available chain and CRL evidence under the [revocation rules](#revocation). An inconsistency invalidates the token. Changes that preserve the required evidence can go undetected (see [Limitations](#limitations)).
13. Its chain is not revoked at or before `genTime`, see below.

Trust settings are per authority name: the trusted roots and, optionally, the required policy. A token of an authority without trust settings, or whose configured trusted roots are empty, is not valid; the two supported configuration entry points both reject an empty set of trusted roots instead of silently falling back to the operating system's trust store.

An anchor is verified when its digest recomputes and at least one of its tokens is valid.

## Revocation

The CRLs captured at stamping time are usually issued before the token's time and show no revocation after their issue. The confirming CRLs close that gap: they are issued at least a grace period after the token's time (24 hours unless configured otherwise).

**Sources.** For each non-root certificate of the chain and each of its CRL distribution points with an HTTP or HTTPS location, there is one source: its locations, the issuer its CRL must come from — the certificate's issuer, or none when the point names a CRL issuer — and whether a CA certificate (basic constraints with `cA` set) or an end-entity certificate names it. Sources with the same locations (joined by spaces) and issuer are listed once, and such a source counts as named by a CA certificate when any of them is, and likewise by an end-entity certificate. A point covers all reasons when it has no `reasons` field or its `ReasonFlags` set bits 1 to 8 (bit 0 is unused). A certificate that names distribution points, but none with an HTTP location covering all reasons, or whose distribution points are malformed, makes the token invalid, as anchoring rejects such tokens.

**Locations** are compared in normalized form, computed on the text as written: drop the fragment and the user information, lower-case the scheme and the host (an IPv6 host keeps its brackets), drop the port when it is the scheme's default, make an empty path `/`, remove dot segments (RFC 3986, section 5.2.4), and keep the rest of the path and the query as written. A location counts only when its scheme is `http` or `https`, its host is one or more non-empty labels of ASCII letters, digits and hyphens joined by dots, or a bracketed IPv6 address written with hexadecimal digits, colons and dots, and its port, if any, is a decimal number of at most 65535.

The confirming CRLs are matched with the sources by content, not by position: they may be stored in any order, and one CRL may count for several sources.

**A confirming CRL counts** for its source when all of the following hold:

- The source names its issuer, and the CRL's `issuer` equals it. A CRL of an indirect CRL issuer cannot be verified, because the issuer's certificate is not stored.
- Its `thisUpdate` is at or after a time: `genTime` plus the grace period to confirm a source, and after `genTime` to show a revocation, see below.
- It is a complete CRL for the source: it carries no `deltaCRLIndicator`, no extension twice and no critical extension other than `issuingDistributionPoint` and `cRLNumber`; an `issuingDistributionPoint`, if present, sets none of `onlySomeReasons`, `onlyContainsAttributeCerts` and `indirectCRL`, sets `onlyContainsUserCerts` only for a source no CA certificate names and `onlyContainsCACerts` only for a source no end-entity certificate names, and its `distributionPoint`, if present, is a full name that names one of the source's locations.
- Its header and its revoked-certificate entries are DER: `thisUpdate`, `nextUpdate` if present, and every revocation time is a `UTCTime` written as `YYMMDDHHMMSSZ` or a `GeneralizedTime` written as `YYYYMMDDHHMMSSZ` with an optional fraction of seconds without trailing zeros before the `Z`; each entry is a `SEQUENCE` of a serial number in minimal `INTEGER` encoding, a revocation time and optional entry extensions; and a reason code is a minimal `ENUMERATED`. A CRL that is not counts for no source.
- Its signature verifies against the certificate of its issuer in the stored chain, whose key usage, if present, permits `cRLSign`, under the same policy as tokens: the signature algorithms in the signed part and outside it are equal and are RSA with PKCS #1 v1.5 padding (parameters `NULL` or absent) or ECDSA (no parameters), each with SHA-256, SHA-384 or SHA-512, or RSASSA-PSS with an explicit SHA-2 hash, MGF1 with the same hash, a salt as long as the hash and the default trailer, in this order; the signature value has no unused bits; the issuer's key is an RSA key (`rsaEncryption`) of at least 2048 or an ECDSA key of at least 256 bits.

**Revocation status.**

- *Revoked* when a CRL that counts for a source, issued after `genTime` (the grace period only guards the conclusion that nothing is revoked), has an entry revoking a non-root certificate of the chain at or before `genTime`: same serial number, an issuer the entry names (the CRL issuer unless a `certificateIssuer` extension names others, for this and every following entry; a `certificateIssuer` without a `directoryName` leaves the issuer unknown, so the entry matches by serial number alone), and the earlier of `revocationDate` and `invalidityDate` at or before `genTime`; `certificateHold` counts as revoked, `removeFromCRL` lifts it. Unknown entry extensions are ignored; of a repeated known one, the last applies. Revocation invalidates that token alone. Only if none remains valid can evidence fall back to a later verified covering anchor. This check, and this status, come before any of the following, whatever the chain's source coverage.
- *NoRevocationSource* otherwise when no non-root certificate of the chain names a source at all. There is nothing to confirm, as distinct from *Confirmed*, which means every source was genuinely checked and found clear; a reader must not treat the two as equally strong evidence.
- *Unconfirmed* unconditionally when at least one non-root certificate names a source and at least one other does not: such a chain can never become *Confirmed*, because the silent certificate's revocation is never checked, and it is not *NoRevocationSource* either, because some certificate did name one.
- *Confirmed* otherwise, when every non-root certificate names at least one source and a CRL issued at least the grace period after `genTime` counts for every one of them.
- *Unconfirmed* otherwise. Insufficient confirmation alone does not invalidate a token. A token with a recomputed status of `Unconfirmed` can still fail other checks, including consistency with the stored status.

A chain that was recorded `"Confirmed"` under the rule in effect before `NoRevocationSource` existed — every non-root certificate names no source at all, and no confirming CRL was stored — remains cryptographically valid: it is not retroactively invalidated merely because it would be recomputed as `NoRevocationSource` today. Verification exposes the status recomputed under today's rule separately from the stored one, so a caller can tell "there was nothing to check" apart from "it was genuinely confirmed," without claiming a stronger historical guarantee than was actually recorded.

**Consistency.** For a token that is not *Revoked*: a stored status of `"Revoked"` is inconsistent, because no stored CRL shows the revocation; a stored status of `"NoRevocationSource"` is inconsistent when the rebuilt chain now has a certificate naming a source, because the historical "nothing to check" claim no longer holds; and a stored status of `"Confirmed"` is consistent only when every source that names its issuer has a confirming CRL that counts for it and was issued after `genTime` — a stored `"Confirmed"` is never flagged inconsistent merely because the rebuilt chain now has zero sources, since that was a legitimately produced status under the rule in effect before `NoRevocationSource` existed, and the stored string alone cannot distinguish that historical case from one computed differently today. The grace period plays no role in any of this, so a verification grace period longer than the anchoring one causes no false report. An inconsistent token is invalid.

## Verifying Independently

Export events, anchors, leaves, evidence and any evidence chunks from a single consistent snapshot.
For example, point all `mongodump` commands at the same isolated restore with writes disabled.
Separate dumps of a changing database can falsely suggest a missing version. The output is concatenated raw BSON:

```bash
mongodump --db=app --collection=Orders_Events --out=evidence
```

Repeat for `IntegrityAnchors`, `IntegrityAnchorLeaves` and `IntegrityAnchorEvidence`. An evidence item
larger than 4 MiB uses `IntegrityAnchorEvidenceChunks`. Export those chunks from the same snapshot
and include `--evidence-chunks` as shown below. When all evidence is inline, the chunks collection
may never have been created. Omit the option and its argument in that case. Supplying a path to a
missing file causes exit code 2.

Use the trusted roots of the timestamp authorities. This example assumes a retained head at sequence
1042. Set `TRUSTED_HEAD_DIGEST` to its hexadecimal digest from the independent archive and use
the sequence number that goes with that digest.

```bash
python3 tools/tamper-evidence-verifier/verify.py check --events evidence/app/Orders_Events.bson --aggregate-type Order --aggregate-id 0f5a9c2e-6b1d-4c3a-9e2f-1a2b3c4d5e01 --anchors evidence/app/IntegrityAnchors.bson --leaves evidence/app/IntegrityAnchorLeaves.bson --evidence evidence/app/IntegrityAnchorEvidence.bson --evidence-chunks evidence/app/IntegrityAnchorEvidenceChunks.bson --trusted-root qualified-tsa=tsa-root.pem --policy qualified-tsa=0.4.0.2023.1.1 --trusted-head "1042:$TRUSTED_HEAD_DIGEST"
```

`--aggregate-id` selects events. `--aggregate-type` selects anchor leaves by the CLR simple name
recorded at anchoring. The genesis hash uses the type stored on the first event. Across a rename,
run the verifier separately for each recorded name. A later covering leaf can compensate for a
timestamp-only failure only within the same run. Before citing a timestamp, require `check` to exit
with code 0 and find an entry in that run's `anchors` array with `verified` and `inclusionValid` both
true, a `leafVersion` at or above the target version and a valid token. A successful exit with no
selected leaves establishes no time bound. `--element-name` identifies a renamed BSON element.

The report omits the token time. In the same dump, find the anchor whose `Sequence` matches the
report's `sequence`. For a `timestamps` entry with `valid` set to true, take the entry at the same
position in the anchor's `Timestamps` array and check that its `Authority` matches the reported
`authority`. Resolve its `TokenHash` through the exported evidence and any chunks. Read `genTime`
from the DER token's `TSTInfo` for the precise bound. The stored `TimestampUtc` truncates it to
milliseconds. The CLI defaults to a 24-hour grace period. Add `--grace-hours 48` to reproduce
the [guide's verification setting](tamper-evidence.md#verification-only-hosts).

`--trusted-root NAME=PEM` trusts a root for the tokens of one authority, a plain `--trusted-root PEM` for every authority; `--policy NAME=OID` requires a policy for an authority's tokens, `--trusted-head SEQUENCE:DIGEST` checks the chain of anchors against a head kept outside the database, and `--grace-hours` sets the grace period of confirming CRLs. These options, `--leaves` and the evidence files need `--anchors`; without it only the stream is verified. `--element-name NAME=STORED` gives the stored name of `AggregateId`, `AggregateType`, `Version` or `Discriminator` for a store whose class maps rename them (for example, data written before these members were pinned, or under a consumer's own class map registered before the event store's). When no event of the stream is found, the report carries a warning and the exit code is 1, because a wrong identifier or element name would otherwise look like an intact empty stream. Unreadable input files and invalid options are reported with exit code 2; event and evidence documents that cannot be read are listed under `malformed` and treated as missing. Leaf documents that cannot be read are listed too, but break the stream and the leaf set as defined above, and an anchor document that cannot be read breaks the chain of anchors without being listed.

It verifies the stream, its anchored leaves and inclusion proofs, the chain of anchors with the leaf sets and the anchor digests from the raw bytes. It checks the token's encoding, structure, imprint algorithm, policy, algorithms, key sizes and signing-certificate usages, and verifies each token's signature and chain with OpenSSL, writing the token, the stored chain as PEM and the trusted roots to files.
For the token being checked, set `ANCHOR_DIGEST` to its anchor's digest in hex and `GEN_TIME`
to its `genTime` in Unix seconds.

```bash
openssl ts -verify -digest "$ANCHOR_DIGEST" -in token.der -token_in -CAfile roots.pem -untrusted chain.pem -attime "$GEN_TIME"
openssl crl -inform DER -in confirming.der -CAfile issuer.pem -noout
```

The first command checks the imprint bytes, the signature and the signing-certificate attribute at the token's time, gated on the stored chain's final certificate being genuinely self-issued (the library's structural check, not OpenSSL's `-CAfile` trust decision, which item 9's Check A and Check B now replace, see below); the second the signature of a confirming CRL. With `-digest`, OpenSSL compares only the imprint bytes, not their hash algorithm, and it ignores unknown extended key usages, so the verifier checks both itself. OpenSSL rejects a CRL issued after `-attime`, so confirming CRLs are not passed to `openssl ts -verify`: the verifier checks their signatures separately and applies the scope and revocation rules above to them.

**Checks A and B without a single chain-validation call.** A single `openssl ts -verify` or `openssl verify` call only reports that *some* path exists, never *which* certificates it used, and RFC 5280 constraints such as the self-issued-certificate exemption from name-constraint checking depend on whether a certificate is a path's own final target — a pairwise `openssl verify -partial_chain -trusted <parent> <child>` call makes the tested certificate that final target, so it can reject a genuine, non-final self-issued intermediate that the complete path exempts. The verifier therefore never uses `-partial_chain` for Check A's per-link or per-position tests: a dedicated primitive verifies a certificate's signature directly against a candidate issuer's public key (dispatching RSA, RSASSA-PSS or ECDSA by algorithm), paired with a name match, with no path-building and no constraint propagation. Check A's per-position uniqueness search enumerates candidate paths with this primitive alone, then validates each whole candidate with a single `openssl verify -show_chain` call requiring exactly as many `depth=` lines as the candidate's own certificate count — ruling out a shorter path through the same fixed candidates silently replacing the one under test — plus the application-policy check below, since neither a bare nor a `-purpose`-qualified `openssl verify` call reproduces the library's `id-kp-timeStamping` enforcement. Check B similarly combines the direct per-link primitive, applied to the stored root's own self-signature unless that root is byte-identical to a configured one, with one whole-chain, exact-depth-count `openssl verify` call restricted to the stored chain's own certificates, so a chain of the same length through a different order of two same-named certificates is still rejected.

**Application policy.** The library's chain validation requires every certificate of a built path to carry no extended key usage extension, or one that includes `id-kp-timeStamping` or `anyExtendedKeyUsage`; the verifier applies the same requirement directly to each certificate of a chain it tests, rather than relying on an OpenSSL purpose flag.

**Test vectors.** [`spec/tamper-evidence/v1`](../spec/tamper-evidence/v1) holds:

- `streams.bson` and `shipment-events.bson` with `streams.json`: raw events of appended, personal-data (with recorded and unrecorded erasures), retroactively sealed, tampered, renamed, empty and aggregate-type-mismatched (`renamed-other-type`, anchored only under a different aggregate type than the one it is verified under) streams, with their genesis values and expected verification results; `shared-ledger`/`shared-shipment` cover two different aggregate types independently anchored under one `AggregateId`, each resolving only its own leaves, and `degraded-evidence` is the stream `anchors.json`'s `eventAnchors` vector reports evidence degrading for.
- `merkle.json`: trees of one to seven leaves with their encoded leaves, roots and inclusion proofs.
- `anchors.bson`, `leaves.bson`, `evidence.bson`, `tsa-root.pem` plus the additional `*.pem` trusted roots named in `anchors.json`'s `trustedRoots`, with `anchors.json`: chained anchors with their digests and sample tokens, including the "test-tsa" authority's confirmed-by-CRL and unconfirmed tokens, the "`<name>`-tsa" authorities' `NoRevocationSource`/partial-source `Unconfirmed`/revoked-despite-missing-coverage chains (the partial-source chain's one existing source is backed by a genuine, confirming CRL, distinguishing it from a source that is simply never checked), and the trust-path matrix — bridging, substituted and inserted certificates, time-window validity, path-length/name/extended-key-usage constraints (including a cross-certificate variant of the path-length case), reordered multisets, shared-key siblings (including generalized to two recorded intermediates, to the token embedding both siblings, to three siblings each constraint-ineligible for a different reason, and to a sibling reaching the *same* trusted root by a different path), a non-final self-issued intermediate, and the link policy for chain certificates (an intermediate signed with SHA-1, an intermediate issued under a 1024-bit RSA key and an intermediate whose ECDSA signature algorithm identifier carries `NULL` parameters, all rejected, and a trusted root whose self-signature uses SHA-1, accepted) — each its own, distinctly named authority, never pooled with another scenario's; the "unknown-elements-tsa" authority's anchor, whose anchor document, timestamp entry, failed-authority entry and leaf document each hold an element this specification does not list and which verifies like any other; `eventAnchors` reports the `degraded-evidence` stream's first version, whose evidence degrades from its first, now-revoked anchor to its second, still-valid one, reproduced both by the fixture replayers and by a real `verify.py check` run over the same committed files.
- `evidence-chunked.json`: an item longer than two chunks, defined by its length, byte `i` being `(i × 31 + 7) mod 251`, with its hash and chunk hashes; 251 is prime, so every chunk differs and their order is pinned. The item is generated, not committed.

```bash
python3 tools/tamper-evidence-verifier/verify.py vectors spec/tamper-evidence/v1
```

## Limitations

- **Evidence is relative to anchors.** A chain only proves consistency up to its last event, and the chain of anchors up to its last anchor; timestamp tokens bound when anchors existed, but anchors rebuilt with fresh tokens are revealed only by a trusted head or anchors replicated outside the database. Deleting the newest events of a stream is detected against completed anchors; deleting the newest anchors together with the streams they cover is detected only against a trusted head kept outside the database.
- **Retroactive sealing** cannot establish when an event was created. Comparing the sealed event with a retained covering anchor corroborates its contents. A valid timestamp token from that anchor or a later covering anchor proves the event existed by the token's time.
- **Erasure records can be forged.** An erasure event involves no secret: anyone with write access can set a recorded value to `null`, remove its salt and append a correctly sealed erasure event, and the value is then reported as erased with a record, exactly like a genuine erasure. Verification cannot tell the two apart. Check the record's `Reference` against the erasure request kept outside the database. Anchors still bound when the record existed, and a record inserted below an anchored version shows in the comparison with the stream's leaves.
- **A verifier that sees only one path may reject more.** Check A is satisfied by any path whose links follow the link policy. A verifier whose X.509 implementation returns a single path, as the library's does, applies the policy to that path alone: when it holds a link outside the policy, for example a cross-certificate signed with SHA-1 between two configured roots, the token counts as invalid although another path would satisfy the check. The reference verifier examines the candidate paths itself and accepts such a token. The difference errs on the safe side: such a verifier never accepts a token the rule rejects.
- **`CreatedUtc` can come from the caller or the store clock.** A valid covering timestamp bounds existence only.
- **Renaming an aggregate class** preserves genesis verification but splits leaf coverage. .NET checks
  the current simple name. New-name leaves still compare normally. The mismatch rule applies only
  [when no comparisons were made](#verifying-a-stream) on an otherwise intact nonempty stream.
  A completeness audit under the new name can miss entirely deleted streams with only old-name leaves.
  Enumerate IDs from completed leaves under every historical name in the original collections and
  [verify each separately](#verifying-independently).
- **Indirect CRL issuers** cannot be verified, so tokens whose chains depend on them stay unconfirmed.
- **Reason-limited distribution points** are sources too, but a CRL of such a point is never complete, so chains whose certificates name them stay unconfirmed.
- **CRLs issued after a certificate expired** may no longer list it, as RFC 5280 permits, so a confirming CRL issued long after the token's time can miss a revocation.
- **Revocation evidence can change without detection.** Verification checks the remaining CRLs against the token and the stored status. A qualifying replacement CRL or removal of redundant evidence can leave these checks satisfied. Removing the confirming CRLs and resetting the status to `"Unconfirmed"` together can also go undetected. Preserve anchors and their original evidence independently in WORM storage.
