# NuGet Central Package Resolver

## What this workspace is

Greenfield project. `nuget-resolver-spec.md` is a Russian-language functional spec (ТЗ) for a .NET console tool that takes a declarative list of NuGet packages with version constraints plus a target TFM, computes a consistent set of central versions, and writes `Directory.Packages.props` for Central Package Management (CPM) with Central Package Transitive Pinning. As of 2026-12-21 the solution builds and task 1 is implemented: `NuGetResolver.sln` in the workspace root with the app (`src/NuGetResolver/`) and its tests (`tests/NuGetResolver.Tests/`), both on net8.0 with the SDK pinned to 8.0.x. `Domain/` (the domain model: versions, ranges, IDs, requirements, the metadata-read contract, statuses and diagnostics) and `Configuration/` (the strict `requirements.json` parser) hold code covered by the test suite. `Collector/`, `Storage/`, `Solver/`, `Output/` and `Commands/` exist but are still empty (kept in git by `.gitkeep`), and `Program.cs` is a placeholder entry point until the CLI of task 7 — there is no resolution, cache, network, output or CLI yet.

- The spec is the source of truth and is **deliberately stricter than NuGet's own behaviour**. Read the relevant section (see the table at the end) before implementing — most rules below are not guessable from the project name.
- Prose is Russian; input JSON keys, CLI statuses and cache states are English.
- Scope is fixed by spec §2. Out of MVP: analysing or editing `.sln`/`.csproj`/`PackageReference`/source, multi-TFM props files, CVE or breaking-change scanning, DSL/GUI/database/server, full transitive pinning, restore-per-combination. Don't expand it.
- Spec §14 gives a recommended build order (domain model, JSON parser and fixtures first; real feeds late). The order may change as long as the semantics and acceptance criteria hold.
- The machine's default `dotnet` SDK is **10.0.100** (8.0.4xx and 9.0.306 are also installed) as of 2026-12-21 — re-check with `dotnet --list-sdks` — but `global.json` pins this workspace to the **8.0.x** branch (decisions are listed under «Layout and commands»). The tool's own TFM is fixed at net8.0 and is independent of the TFM being analysed (one per run, e.g. net6.0, net8.0, net10.0).

## Layout and commands

The workspace root is the solution root — there is no intermediate `NuGetResolver/` folder. Spec §8 mandates **exactly two `.csproj`** — the app and one test project — split by namespace and folder, not by assembly. No DI container, no database. Namespaces follow the folders: `NuGetResolver` is the root namespace, each folder under `src/NuGetResolver/` is `NuGetResolver.<Folder>`, and tests live in `NuGetResolver.Tests`.

```text
<workspace root>/
  global.json                pins the 8.0.x SDK branch
  NuGetResolver.sln
  src/NuGetResolver/          Program.cs (placeholder until the CLI of task 7)
    Configuration/            strict JSON validation → domain model (task 1, implemented)
    Domain/                   versions, ranges, IDs, requirements, metadata, graph, results, diagnostics (task 1, implemented)
    Collector/                fetch and normalise feed metadata, update cache (the only networked code) — empty until task 6
    Storage/                  JSON file cache, version index, snapshot and completeness info — empty until task 4
    Solver/                   offline search, natural resolution, pin/version optimisation — empty until tasks 2–3
    Output/                   deterministic XML and JSON report — empty until task 7
    Commands/                 CLI orchestration and result validation — empty until task 7
  tests/NuGetResolver.Tests/  Domain/, Configuration/ (mirror the app folders), Fixtures/requirements/*.json
```

The five empty folders are kept in git by a `.gitkeep` placeholder each — git does not track empty directories, so without it the §8 layout would disappear on commit or clone.

Commands, run from the workspace root:

```sh
dotnet build NuGetResolver.sln -p:TreatWarningsAsErrors=true   # the bar: 0 warnings, 0 errors, xUnit analyzers included
dotnet test NuGetResolver.sln                                   # must pass with no network
dotnet test NuGetResolver.sln --filter "FullyQualifiedName~T02" # one spec scenario by its ID
```

`Program.cs` is a placeholder entry point until task 7 builds the real CLI.

Decisions fixed at scaffolding (2026-12-21):

- **Target framework — `net8.0` for both projects.** This is the TFM of the tool itself; the TFM under analysis comes from `requirements.json` and does not depend on it.
- **SDK — the 8.0.x branch via `global.json`** (`version` 8.0.100, `rollForward: latestMinor`): the machine default 10.0.100 is not picked up and no net8.0 targeting pack needs downloading. `dotnet --version` prints 8.0.x from the workspace root.
- **Test framework — xUnit 2.9.3** with `xunit.runner.visualstudio` 4.0.2 and `Microsoft.NET.Test.Sdk` 18.13.0; no coverlet.
- **NuGet packages — `NuGet.Versioning` 7.9.1 and `NuGet.Frameworks` 7.9.1**, the app's only package dependencies. Keep them on 7.x: the 8.0.x releases ship assets only for net10.0 and net472, so on net8.0 they produce NU1701, which is an error under warnings-as-errors.
- **No `Directory.Packages.props` in the repository.** Package versions are written directly in the two `.csproj` files.

CLI surface (spec §12; exact syntax may change, semantics may not):

```text
nuget-resolver collect  requirements.json
nuget-resolver resolve  requirements.json --offline --output Directory.Packages.props
nuget-resolver resolve  requirements.json --refresh
nuget-resolver cache verify
nuget-resolver validate requirements.json --props Directory.Packages.props
```

`resolve` without `--refresh` never contacts feeds. Exit codes must be meaningful; Ctrl-C must cancel promptly and cleanly.

## Git

- **Commit straight to `main`** unless the user asks for a different branch or flow. This is the repository owner's standing decision (2026-12-21): never create branches on your own initiative.

## Architecture boundaries

- **Collector and Solver are independent.** Solver is strictly offline: no network, and it reads metadata only through an interface over a stable snapshot of the cache. Only the orchestrator (`Commands`) may collect missing data and re-run the solver. Fully offline mode issues **zero** requests even when the cache is incomplete.
- **Not a NuGet Restore reimplementation.** Don't depend on NuGet's internal Restore API; graph and search primitives are our own. Use `NuGet.Versioning` and `NuGet.Frameworks` for version and TFM semantics; `NuGet.Protocol` or a small own V3 client is acceptable for the wire protocol. If you have to reimplement their equivalents, cover the NuGet semantics with tests.
- Our natural-resolution model is only an **approximation** of NuGet. A result counts as NuGet-verified only after a real restore on a synthetic project (`validate`, spec §11) — one restore on the final graph, never per combination, reading `project.assets.json`. Keep that status (`NotRun`/`Passed`/`Failed`) separate from the search status and never present an unvalidated graph as confirmed.
- Cache = JSON flat files in the spec §9.2 layout with a schema version and atomic writes. Cache normalised metadata, not `.nupkg`s. Store dependency groups for all TFMs, not just the current run's, and distinguish absent group / empty group / unknown metadata / confirmed-no-dependencies.
- Never merge metadata for one package identity across feeds. Honour applicable source mappings; when the source is ambiguous, report a conflict or use an explicitly configured priority. The metadata source must match the feed policy used by the final restore. Cache paths must be traversal-safe and case-conflict-free. A feed's `PackageSource.Name` is its NuGet.Config key verbatim (inner spaces allowed, e.g. «Microsoft Visual Studio Offline Packages») and is never a path segment — safe path keys for feeds are built by Storage, not taken from the name.

## Rules that are easy to get wrong (all mandatory)

### Resolution and pinning (spec §6, §7, §10)

- Every ID in `packages` is a root and **always** appears in the output, even when it is also a transitive dependency of another root. Exactly one `PackageVersion` per ID, stable sort by ID, no floating versions.
- A `constraints`-only package is **not** a root. If it is absent from the graph it must not be pinned, must not appear in props, and must not be required to exist in any feed. A pin must never create a new root dependency.
- Natural resolution runs **first**, then the constraint is checked — constraint ranges are never folded into the natural choice. Pin only when the natural version violates the constraint, at a version that keeps the whole graph valid.
- Changing a pin changes the graph: requirements from the old version are withdrawn and unreachable packages removed, so active constraints are **not** monotonic. Test every extra pin by removing it and re-resolving.
- Greedy pin removal gives only local minimality. Never report `Optimal` without a complete search. Own backtracking with constraint propagation and branch-and-bound is the suggested approach (MRV, newest-first); Z3/OR-Tools are not required.
- Freshness = sum of ranks over the fixed root set (rank 0 = newest candidate per root). Don't score the variable-size transitive graph. `minimal` = fewest pins, then freshest roots; `latest` = freshest roots, then fewest pins. Ties prefer fresher root versions, then lower pin versions, in stable ID order — formalise the exact rule in code and tests.
- Dependency groups: use the single nearest compatible group by NuGet's rules. Never apply all groups of one version; never map a package's major to a .NET major. Meta-packages and packages without lib assets are not rejected for that reason alone.
- With `allowPrerelease: false` prerelease versions are never selected; an explicitly requested version that violates the policy is diagnosed, not silently skipped — an exact prerelease version or any range in which no stable version exists at all (`[5.0.0-beta,5.0.0)`) is `InvalidInput` at parse time. With `allowPrerelease: true` only the policy applies to root ranges (`PackageVersionRange.SatisfiesAsRoot` — `*` and `[1.0.0,)` admit prerelease), while a dependency's range additionally needs a prerelease bound (`SatisfiesAsDependency`, NuGet's rule) — a decision taken while doing task 1, pinned by the T16 tests.

### Downloadability and HTTP (spec §9.4–9.6)

- Metadata presence is **not** enough. Every selected version — roots, extra pins **and** ordinary transitives — needs a confirmed probe GET of the real `.nupkg` from the feed its metadata came from: 200/206 with actual package bytes. A Range request for a few KB is fine; stream, don't buffer. HEAD, successful metadata, or an HTTP 200 HTML login page do **not** count. If the server rejects Range (416), retry with a plain streaming GET. Availability is recorded per feed + package + version and never carried across feeds; another allowed source may be tried for the same version.
- **A package-level 403 on an internal feed is normal**: mark that version `Unavailable` for that feed and keep collecting — it is not a source-wide auth failure. 403 on the service index is `SourceAccessDenied` (source data incomplete; don't conclude its packages are missing). 401 is an auth failure, never a missing version. Package-level 404/410 is `Unavailable`.
- Transient failures (408, 429, temporary 5xx, timeouts, dropped connections) are retried — recommended defaults: 3 attempts total, exponential backoff with jitter, 1 s initial delay capped at 30 s; honour `Retry-After` — and on exhaustion recorded as `Unknown`, never `Unavailable`. Package-level 403/404/410 are not transient: don't retry-spam them, but a later refresh must re-check them.
- Cache states are `Available` / `Unavailable` / `Unknown`, each with its reason, attempt count, HTTP status and check time, and with a TTL separate from metadata. Never disable TLS verification.
- Availability results are bound to a safe access-context identifier — never to a secret or anything derived from one — and a credential change must trigger re-evaluation.

### Status honesty (spec §12)

- Search statuses (exact names): `Optimal`, `Feasible`, `Unsatisfiable`, `IncompleteMetadata`, `SearchLimitReached`, `InvalidInput`, `CollectionFailed`, `ValidationFailed`.
- `Unknown` availability is not proof of absence. `Unsatisfiable` and `Optimal` are **forbidden** without sufficient metadata completeness. A search limit yields `SearchLimitReached`, with the best result reported as `Feasible` plus the reason it stopped.
- On failure, never overwrite an existing valid props file with partial or invalid output; write atomically. Same requirements + policy + snapshot must give byte-identical XML.

### Input (spec §4)

- NuGet `VersionRange` semantics, never string comparison (`2.10.0 > 2.9.0`). `*` is the only floating range required for MVP; reject unsupported expressions explicitly. Prefer `[v]` for exact versions.
- Package IDs are case-insensitive: reject duplicates after normalisation. An ID present in both `packages` and `constraints` takes the intersection; an empty intersection for a root is a resolution error.
- A package ID must satisfy NuGet's own ID syntax (`^\w+([.-]\w+)*$`: words of letters, digits and `_` separated by single `.` or `-`); anything else — path separators, leading/trailing dots, invisible format characters — is `InvalidInput`. `PackageId.NormalizedValue` is an upper-case key consistent with `PackageId` equality for in-memory dictionaries; it is not a cache-path key (Storage builds those and detects case collisions).
- A target TFM must be a concrete supported platform with a non-zero version for which `NuGet.Frameworks` builds a canonical short name — so a portable framework without a known profile, `any` or a zero version is never valid. The value of `targetFramework` is additionally restricted by the input policy of `TargetFrameworks.ParseInput` (the one place it is described, pinned by tests): .NET / .NET Core (e.g. net8.0, netcoreapp3.1), .NET Standard and the released .NET Framework 2.0–4.8.1 only — other families (portable/PCL, UWP, Xamarin, Silverlight, Tizen, …) and strings NuGet silently reads as another platform (`net10` is .NET Framework 1.0) are `InvalidInput`. That policy applies to user input only: TFMs read from feed metadata go through `TargetFrameworks.Parse`, never `ParseInput`.
- Keep JSON parsing separate from the internal requirements model so a future DSL can reuse the solver unchanged.

### Secrets (spec §4.4)

- One shared `username`/`password` for all feeds, passed via CLI or `NUGET_RESOLVER_USERNAME` / `NUGET_RESOLVER_PASSWORD`. Public feeds must work with no credentials.
- Never write secrets, tokens, `Authorization` headers or secret-bearing URLs into the cache, snapshot, props, report, error messages or logs. Never send credentials to public feeds, untrusted hosts or across redirects — re-check before forwarding the header. No real credentials in examples or tests.

## Testing

- The main suite runs with **no network**: synthetic metadata and JSON fixtures under `tests/NuGetResolver.Tests/Fixtures/`. Live feed and restore tests are opt-in only.
- Spec §13 defines the required scenarios **T01–T39** — implement against them and keep the IDs in test names.
- Exhaustive enumeration over small fixtures is the oracle for `Optimal` (T26). Retry and delay tests use controlled clocks, never real waiting. HTTP classification is tested with simulated responses.
- A `README` covering usage, input format, examples, statuses, cache, model limitations and validation is an MVP acceptance criterion.

## Read before changing

| Area | Spec section |
|---|---|
| Requirements format, version ranges, feeds, credentials | §4 |
| Output props and JSON report | §5 |
| Hard constraints, natural resolution, conditional constraints, pin minimisation | §6 |
| `minimal` vs `latest`, freshness metric | §7 |
| Architecture and allowed NuGet libraries | §8 |
| Collector, cache layout, downloadability, HTTP classification, retry | §9 (esp. §9.4–9.6) |
| Solver structures, search, TFM compatibility | §10 |
| Restore validation on a synthetic project | §11 |
| CLI commands and statuses | §12 |
| Tests T01–T39 and acceptance criteria | §13 |
