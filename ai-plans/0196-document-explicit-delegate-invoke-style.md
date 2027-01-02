# Document explicit delegate .Invoke() style and update existing calls

> Issue: [#196](https://github.com/chA0s-Chris/Chaos.Mongo/issues/196)

## Rationale

This repository prefers to invoke delegates explicitly, `configure.Invoke(builder)` rather than `configure(builder)`, because the explicit form shows at the call site that a delegate runs and not a method or local function. `CODESTYLE.md` doesn't say so, and the code mixes both forms: a semantic scan found 169 direct invocations in 85 files below `src/` and `tests/`. Documenting the rule and converting these calls makes the code consistent and gives contributors and agents something to follow.

## Acceptance Criteria

- [ ] `CODESTYLE.md` states in its section `Repository-Specific Rules` that delegates (`Func<…>`, `Action<…>`, custom delegate types and events) are invoked with `.Invoke(...)`, that null-conditional calls use `?.Invoke(...)`, and that methods and local functions are still called directly. It shows one example of the explicit form and the direct form it replaces.
- [ ] No direct delegate invocation remains in `src/`, `tests/` or `benchmarks/`. The implementer verifies this with a semantic check based on Roslyn symbols that covers every project of `Chaos.Mongo.slnx` for all its target frameworks.
- [ ] The implementer compares the compiled method bodies of the four libraries under `src/`, built in Release for both target frameworks, before and after the change, and they are identical.
- [ ] Apart from `.Invoke` at the converted calls and whitespace and line breaks that the code cleanup changes because of it, no C# code changes.
- [ ] The Release build of the solution has no warnings, and the complete test suite passes.

## Technical Details

- The rule goes into `Repository-Specific Rules`, because the sections above it are synced from repo-baseline and a local edit there fails `dotnet repo-baseline check .`.
- The rule stays a documented convention without automatic enforcement. Neither the ReSharper inspections and cleanup that this repository runs nor the .NET code-style analyzers have a rule for the direct form; `csharp_style_conditional_delegate_call` covers only the null check. A ReSharper custom pattern would only be a local hint, because CI doesn't run the inspections, and a custom analyzer would be one more project to build, test and maintain for a purely stylistic rule. The cleanup also doesn't turn `.Invoke(...)` back into the direct form.
- Text search can't find the calls, because a direct invocation looks like a call of a method or local function. In Roslyn, a direct invocation is an `InvocationExpressionSyntax` whose symbol has `MethodKind.DelegateInvoke` and whose expression doesn't itself name that `Invoke` method. The tool for this check is not committed.
- The compiler emits the same `callvirt Invoke` for both forms, which is why the method bodies can be compared exactly. None of the 169 calls is inside an expression tree, where the two forms could differ.
- Existing tests cover the converted calls, so the change needs no new tests. The public API, the packages and the documentation under `docs/` stay unchanged.
