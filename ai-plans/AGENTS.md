<!-- Managed by repo-baseline (https://github.com/chA0s-Chris/repo-baseline). Do not edit; change it there. -->

# AGENTS.md for AI plans

*Version 1.2*

This directory contains Markdown plans and plan deviation records, plus this instruction file. These documents follow the [Guided Coding](https://kenny-codes.net/docs/guided-coding/) approach.

File names begin with the four-digit issue number and a short kebab-case description. When an issue has multiple documents, insert a zero-based sequence after the issue number, for example `0015-0-feature.md`, `0015-1-optimization.md`, and `0015-2-plan-deviations.md`. Do not rename or restructure completed historical plans solely to conform to the current rules.

## How to Write Plans

Preserve existing formats, including three-section plans with design choices in Technical Details, unless the project or user explicitly requires migration. Other project requirements still apply.

Start new plans, including follow-ups, with a `# Title` and source issue link. Use these four [RDAT](https://kenny-codes.net/docs/guided-coding/plan-structures/#rdat) sections in order.

1. **`## Rationale`** — Explain the problem and intended outcome.
2. **`## Decisions`** — Make the solution understandable here. Distinguish binding requirements from material engineering choices. Include compatibility guarantees and other behavior that must be preserved. State outcomes and brief reasons where helpful. Verify assumptions and note any remaining assumption beside the affected decision. Use stable IDs (`D1`, `D2`, …). Update references together and never reuse retired IDs. End with an unnumbered **Out of scope** note only for exclusions explicitly discussed and confirmed by the user. Exclusions need no verification. Required negative behavior does.
3. **`## Acceptance Criteria`** — Use observable branch-verifiable tasks, e.g. `- [ ] An omitted format produces CSV. (D1)`. Cite the applicable decisions for behavior and its tests. Include automated coverage for behavior changes. Name the verifier, action and expected result for manual checks. Require microbenchmarks only for relevant performance risks or requirements. Inherit repository checks without repeating them. A necessary general check with no specific decision may omit IDs. Never invent a decision, for example to justify such a check.
4. **`## Technical Details`** — Record ordinary scope constraints, integration points, non-obvious test scenarios and deferred questions with their impact. Resolve questions essential to implementation before starting. Verify existing references and mark proposed additions. Prefer minimal contract examples over implementation bodies. Omit routine steps, repeated decisions and review history.

Allocate each new ID above the largest number ever used in this plan. When retiring the highest ID, retain it just below `## Decisions` as `<!-- Last allocated decision ID: D3 -->` (example for D3). Use the larger of the recorded and visible numbers, even across sessions. Keep the comment only while the recorded number exceeds all remaining IDs, including when none remain.

Cover each numbered decision by meaning. Verify everything feasible on the branch. In Technical Details, cite the decision on any corresponding PR/MR item under the following default labels, omitting unused lists. Use explicit project overrides consistently from drafting through publication. Clarify ambiguous mappings before proceeding.

- `Verified by PR/MR checks:` covers outcomes only hosted checks can verify. Require a pass for the owning PR/MR’s current head before merge. For a synthetic merge, verify both the source head and the reviewed target revision.
- `PR/MR description must include:` covers only requirements about the description itself. Explain the substance in the published description.

Propose follow-ups for post-merge work and link them when available. Create issues only with explicit authorization.

For stacks, explain the split in Rationale. Share decision IDs across layers. Group criteria under `###` layer headings. Assign each criterion and PR/MR item to one layer. Put cross-layer outcomes in the highest layer that can verify them. Under `### Stack Design` in Technical Details, list exact branches bottom-to-top, their purpose, dependencies and special verification boundaries.

Write the shortest complete plan. Use soft ceilings of five rationale sentences and, for one PR/MR, about 500 words and eight each of decisions, criteria and technical bullets. For stacks, allow about 300 shared words plus 200 per layer and up to six criteria per layer, with as many shared decisions as needed. There are no minimums. Remove repetition, preserve scope and never pad, split or reject a plan based on counts.

## How to Write Plan Deviation Files

When users find substantial issues in the Guiding Phase and create new plans to fix these, a single plan deviation file sums up the differences from the original plan and its follow-up plans. They do not use the same structure as plans, you can use any format that clearly communicates the differences. Often, a feature-based approach is appropriate.

While the format is flexible, include the following information:

- Reference every plan included in the comparison.
- Describe what was originally specified, what the codebase actually does, and why the change was made.
