# Index Management

Chaos.Mongo extends the MongoDB driver's index manager with `CreateOneOrUpdateAsync`. It creates a missing index and recreates an existing named index when its specification differs from the desired definition.

GridFS buckets manage their own indexes and never drop or recreate one; see [GridFS: Indexes](gridfs.md#indexes).

```csharp
using Chaos.Mongo;
using MongoDB.Driver;

var collection = mongo.GetCollection<User>();
var index = new CreateIndexModel<User>(
    Builders<User>.IndexKeys.Ascending(user => user.Email),
    new CreateIndexOptions
    {
        Name = "email_unique",
        Unique = true
    });

await collection.Indexes.CreateOneOrUpdateAsync(
    index,
    cancellationToken: cancellationToken);
```

Explicit names make it possible to compare and replace an existing definition predictably. Index creation is commonly placed in an idempotent [database configurator](configurators.md) or [migration](migrations.md), depending on whether the change is startup configuration or a versioned database transition.

## Resolving a Conflicting Index

`CreateOneOrUpdateAsync` has two overloads, one without and one with a session:

```csharp
Task<string?> CreateOneOrUpdateAsync<TDocument>(
    this IMongoIndexManager<TDocument> indexManager,
    CreateIndexModel<TDocument> model,
    CreateOneIndexOptions? options = null,
    CancellationToken cancellationToken = default);

Task<string?> CreateOneOrUpdateAsync<TDocument>(
    this IMongoIndexManager<TDocument> indexManager,
    IClientSessionHandle session,
    CreateIndexModel<TDocument> model,
    CreateOneIndexOptions? options = null,
    CancellationToken cancellationToken = default);
```

Both complete with the name of the index that was created or updated. The session overload passes the session to every command it sends, including the `listIndexes` calls of conflict resolution and of the `Hidden` read-back described below. MongoDB does not allow `listIndexes` inside a transaction, so do not use the session overload to reconcile an index inside an active transaction.

The method first sends an ordinary index creation. When the driver reports an `IndexOptionsConflict` or `IndexKeySpecsConflict`, it lists the collection's indexes, drops the index that is in the way when the rules below identify one, and creates the requested index again:

- **Which index is dropped.** The existing indexes are checked in this order:
  1. When an index with the requested name already satisfies the request, none is dropped.
  2. Otherwise, an index with the requested name is dropped, even if its keys differ.
  3. Otherwise, the only index whose identity matches the request is dropped: the same key specification and the options that MongoDB uses to tell two same-key indexes apart (`Unique`, `Sparse`, `PartialFilterExpression`, `Collation` and `WildcardProjection`). This makes a rename that keeps the key specification work: the old index is dropped although the new name never existed.
  4. When no index or more than one index matches, the existing indexes stay in place. An unrelated index that shares the keys under a different name, for example a unique and a non-unique index on the same fields, is left untouched.
- **Retries.** After the initial creation, each conflict-resolution loop attempts the creation up to three times. The first attempt runs unconditionally, after the drop if the rules above call for one. When an attempt conflicts again, the next one runs only when a listed index now satisfies the request, for example because a concurrent caller resolved the same conflict. Otherwise, or when the third attempt still conflicts, the method rethrows the original conflict. Dropping an index that a concurrent caller already dropped is a no-op.
- **Index builds in progress.** A listed index with the desired definition is not reported as success on its own, because `listIndexes` also includes indexes that are still being built. The method returns only once a creation succeeds, which makes MongoDB wait for a matching build in progress, and a failed build, for example `DuplicateKey` when adding uniqueness, surfaces to every caller waiting on it.
- **Text indexes.** The server stores a text index's key specification as `{_fts: "text", _ftsx: 1}` with the indexed field names in a separate `weights` document, so the comparison uses the actual indexed fields. They are the key specification's `"text"`-marked fields together with the fields of `CreateIndexOptions.Weights`, because MongoDB also indexes a field declared only through `Weights`. The position of the text group within a compound key is part of the key specification: moving a non-text field from before to after the text group, for example from `{other: 1, field: "text"}` to `{field: "text", other: 1}`, is a key change. Each field's weight, `DefaultLanguage`, `LanguageOverride` and `TextIndexVersion` are compared as well, with the server defaults (`1` per field, `"english"`, `"language"` and `3`) for values the caller did not set.
- **Wildcard indexes.** `WildcardProjection` is compared, so a same-name wildcard index whose projection changed is replaced. MongoDB treats the projection as part of a wildcard index's identity, so wildcard indexes with different projections can coexist on the same keys, and renaming one leaves a sibling with a different projection untouched.
- **2d indexes.** `Bits`, `Min` and `Max` are compared, with the server defaults (`26`, `-180` and `180`) for values the caller did not set.
- **`Hidden` and `StorageEngine`.** Both are compared for every index type, `Hidden` defaulting to `false` on the side that did not set it, so a same-name index whose visibility or storage engine configuration changed is replaced.
- **`Hidden` read-back.** Some MongoDB server versions (observed on 7.0.45, fixed by 8.0.34) accept a creation that differs from an existing same-name index only in `Hidden` without reporting a conflict, and leave the visibility unchanged. When the caller sets `Hidden` explicitly, the method reads the index back after the initial creation succeeds. A mismatch drops and recreates the index before any conflict-resolution loop runs; the recreated index is not read back again. If that recreation conflicts, it is resolved in its own loop as described above, and if that loop rethrows, the conflict is resolved once more in a fresh loop. Without an explicit `Hidden`, no read-back happens.
- **Collation.** A `Collation` is compared by its effective document. An explicit `simple` collation matches an existing index without a collation, the way `listIndexes` reports it; an omitted collation does too, unless the collection has a non-simple default collation (see below). Once a conflict is caught, the method resolves the collation against the server when the literal value cannot be trusted: it creates a throwaway sparse index with that collation on a key that cannot collide with a real index, reads back the collation the server stored and drops the throwaway index again.
  - An explicit non-simple collation is always probed, because MongoDB fills unset fields from locale-specific defaults that cannot be reproduced locally.
  - An omitted collation inherits the collection's default collation. It is probed when an existing index with the same keys stores a collation, or when the same-name index appears to satisfy the request despite the conflict. The latter detects an explicitly `simple` index that must be replaced because the omitted collation inherits a non-simple collection default.
  - The probe never runs on the path without a conflict, and probes do not count as creation attempts.
  - The probe uses the same `CreateOneIndexOptions` as the real index, such as `CommitQuorum` and `MaxTime`. A time-series collection rejects a sparse index on a measurement field, so there the probe is retried without `Sparse` and builds across the whole collection; `MaxTime` applies to that build as well.
  - Removing the throwaway index is best-effort: it runs with its own bounded cancellation token instead of the caller's. If that removal fails, the throwaway index may remain, and the result or exception of the call is kept.
- **64-index limit.** The probe needs one spare index slot, because it is a real index. When the collection is already at MongoDB's 64-index limit, the probe fails with `CannotCreateIndex`, and the method throws the original conflict instead. A rename that would keep the final index count unchanged still fails in that case; free an index slot first.

`CreateOneOrUpdateAsync` throws `MongoCommandException`:

- when MongoDB reports an error other than an index conflict;
- for a conflict whose failed command carries an empty index name;
- with the original conflict, when a conflict-resolution loop runs out of attempts or no listed index satisfies the request after a repeated conflict;
- with the original conflict, when the collation probe cannot be created with `CannotCreateIndex`, for example at the 64-index limit.

## Dropping an Index

`DropOneIfExistsAsync` drops a named index and ignores the error when the index or its collection does not already exist, so retiring an index stays idempotent:

```csharp
using Chaos.Mongo;

await collection.Indexes.DropOneIfExistsAsync(
    "email_unique",
    cancellationToken: cancellationToken);
```

Overloads accept a `DropIndexOptions` and a `IClientSessionHandle`, matching the driver's own `DropOneAsync` overloads. Any other error, such as an invalid index name, still throws `MongoCommandException`.

## Related Documentation

- [Database Configurators](configurators.md)
- [Database Migrations](migrations.md)
- [GridFS](gridfs.md)
