<!-- BEGIN repo-baseline: code-style -->
## Code Style Guidelines

The code style is configured in `.editorconfig` and `.repo-baseline/ReSharper.DotSettings`. This file describes it for people and agents.

Rules that apply to this whole repository go into a section `Repository-Specific Rules` after the shared rules; rules for one subtree only may go into a nested `AGENTS.md` there. A repository rule that replaces a shared rule names the rule it replaces.

### General
- Follow the [.NET Coding Conventions](https://learn.microsoft.com/en-us/dotnet/csharp/fundamentals/coding-style/coding-conventions)
- Use `PascalCase` for class names, method names, and public members
- Use `camelCase` for local variables, local constants, and parameters
- Use `_camelCase` for private instance fields, readonly or not
- Use `PascalCase` without a prefix for private static fields, static readonly fields, and constant fields
- Use `IPascalCase` for interfaces
- Use meaningful and descriptive names
- Keep methods small and focused (ideally < 30 lines)

### Types and Constructors
- Do not use primary constructors on classes. When a class needs a constructor, declare an explicit one; do not add an empty constructor only to satisfy this rule
- Assign constructor dependencies to `private readonly` fields (or to properties where the type exposes them)
- Positional records and positional record structs remain fine - the rule covers classes only

### Formatting
- Use 4 spaces for indentation (no tabs)
- Use `var` for local variables
- Use CLR types instead of C# aliases (Int32 vs int, String vs string, Boolean vs bool)
- Block bodies and expression-bodied members are both permitted
- Use string interpolation (`$"Hello {name}"`) over string concatenation
- Use `nameof()` when referencing parameters, properties, or methods
- Always use parentheses for clarity in expressions
- Explicit casts may stay even when redundant, for example a widening cast of every operand in `checked` arithmetic
- Name an argument at the call site when the value alone does not convey its meaning, as a boolean literal rarely does (`Apply(migration, commit: false)`). The `Zorn` cleanup profile keeps `ArrangeArgumentsStyle` off, so cleanup preserves these names instead of rewriting them to positional form

### Documentation
- Add XML documentation for public APIs in reusable library projects. Application and executable projects do not require XML documentation merely because a type is public; document externally consumed contracts and non-obvious behavior where useful.
- When XML documentation is required, include:
    - Summary of what the member does
    - Parameters with `<param>` tags
    - Return values with `<returns>`
    - Exceptions with `<exception>`
- Example for methods:
  ```csharp
  /// <summary>
  /// Retrieves a patient by their unique identifier.
  /// </summary>
  /// <param name="patientId">The unique identifier of the patient.</param>
  /// <returns>The patient if found; otherwise, null.</returns>
  /// <exception cref="ArgumentException">Thrown when <paramref name="patientId"/> is empty.</exception>
  public async Task<Patient> GetPatientByIdAsync(string patientId)
  ```

- Use /// comments for non-trivial implementation details
- Prefer self-documenting code over excessive comments
- Document all public types and members in shared libraries

### Imports
- Sort usings alphabetically without placing `System.*` first
- Remove unused usings
- Do not separate usings into groups:
  ```csharp
  using Microsoft.Extensions.DependencyInjection;
  using MyProject.Features.Common;
  using System;
  using System.Collections.Generic;
  ```

### Error Handling
- Use specific exception types when possible
- Include meaningful error messages
- Use try-catch only when you can handle the exception
- Use `throw;` to rethrow exceptions without losing stack trace
- Use `ArgumentNullException.ThrowIfNull()` for null checks
- Use `String.IsNullOrEmpty()` for string validation

### Suppressing Inspections
- Suppress a finding only where this file or a repository rule allows it, and give the reason in a comment
- Suppress with `// ReSharper disable once <InspectionId>` directly above the statement
- `disable once` covers only the first finding of that inspection in the statement. When a statement has several, for example a lambda that captures two disposed variables, put `// ReSharper disable <InspectionId>` above the statement and `// ReSharper restore <InspectionId>` below it

### Nullability

- Nullable reference types are enabled for every project, and nullable warnings are errors in every build configuration
- Never suppress nullable warnings - no `#nullable` directive, and no nullable diagnostic in a `NoWarn` list. A repository that vendors third-party sources may exempt exactly those directories in its local build files
- Prefer guard clauses, validated locals, pattern matching, and nullable-flow attributes over the null-forgiving operator (`!`)
- Have validation return the proven values instead of forgiving them afterwards - `[MemberNotNull]` only covers members of the containing type, so it cannot carry a post-condition about a parameter's members
- Do not repeat `!` after a value has been validated - carry the proven value in one non-nullable local
- In tests, `!` is unnecessary after a FluentAssertions `Should().NotBeNull()` on the same expression, and fixture members assigned in `[SetUp]`/`[OneTimeSetUp]` need no `= null!` initializer because NUnit.Analyzers suppresses the warning
- Use `!` only for invariants nullable flow analysis cannot establish - framework-injected members and deliberately invalid `null!` inputs in argument-validation tests - and make such uses obvious from the surrounding code or add a short comment
- `dotnet jb inspectcode` reports redundant uses as `RedundantSuppressNullableWarningExpression`
- ReSharper's nullable-contract inspections (`ConditionalAccessQualifierIsNonNullableAccordingToAPIContract`, `NullCoalescingConditionIsAlwaysNotNullAccordingToAPIContract`, `ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract`) are not compiler warnings, so the rule against suppressing nullable warnings does not cover them. Remove the reported guard when something enforces the annotation at runtime, and keep it when nothing does, for example for inbound request members, persisted values that can be null, members declared with `= null!`, extension method receivers, or values that a third-party library forwards
- Mark a kept guard with `// ReSharper disable once <InspectionId>` directly above it, followed by one comment line that says what can make the value null at runtime. Do not use file-level `ReSharper disable` comments for these inspections

### Async/Await
- Use `async`/`await` instead of `.Result` or `.Wait()`
- Suffix async methods with `Async` (e.g., `GetDataAsync`)
- Avoid `async void` (except for event handlers)
- Use `ValueTask<T>` for performance-critical paths
<!-- END repo-baseline: code-style -->

### Repository-Specific Rules

- Warnings are errors in Release builds and in CI, so code changes must not generate warnings.
- Invoke delegates (`Func<…>`, `Action<…>`, custom delegate types and events) explicitly with `.Invoke(...)`, and with `?.Invoke(...)` when the delegate can be null. The call site then shows that a delegate runs. Methods and local functions are still called directly:
  ```csharp
  configure.Invoke(builder);   // not: configure(builder);
  Changed?.Invoke(this, args);
  ```
- Expose types and members publicly when consumers need them for configuration, extension, or testing. Keep implementation details non-public, and treat every new public API as a compatibility commitment.

#### Naming of Public Types

These naming rules apply to the public types of the production libraries under `src/`. Internal types, such as `MongoOutbox` and `MongoEventStore<TAggregate>`, are not covered.

- Types in the core `Chaos.Mongo` package carry the `Mongo` prefix, `IMongo…` for interfaces: `MongoOptions`, `IMongoLock`, `MongoQueueBuilder<TPayload>`.
- Types in the feature packages `Chaos.Mongo.EventStore`, `Chaos.Mongo.GridFS` and `Chaos.Mongo.Outbox` are named after their feature concept, without the prefix: `IEventStore<TAggregate>`, `Aggregate`, `IGridFSBucket<TMetadata>`, `GridFSFile<TMetadata, TFileId>`, `IOutbox`, `OutboxMessage`.
- Extension classes are named after the type they extend, for example `MongoBuilderExtensions` and `ServiceCollectionExtensions`.
- A few existing types do not follow these rules. They are kept for 1.0 and are not a precedent for new types: `ICollectionTypeMap` in the core package, and `MongoEventStoreBuilder<TAggregate>`, `MongoEventStoreOptions<TAggregate>` and the five `Mongo*Exception` types of `Chaos.Mongo.EventStore.Errors` in the event store.
- Members of `MongoDefaults` are named `<Feature><Setting>` with the feature in the singular, for example `QueueBatchSize`, `LockRetryDelay` and `MigrationLockName`. Switches that apply to the whole library, such as `RunConfiguratorsOnStartup`, need no feature prefix.
