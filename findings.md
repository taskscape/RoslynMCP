# RoslynMCP reliability findings

Reviewed revision `be9fb0b` on Windows with .NET SDK 10.0.303. Priorities reflect the effect on callers. Reproductions used temporary workspaces and the MCP stdio interface unless otherwise stated.

## P1 · Resolved

All four regression cases reproduced before the fixes. The full `scripts/Test-CSharpMcp.ps1` verification passed afterward, including all 162 .NET tests.

### A rename preview can silently change behavior in an independent linked project

**Fixed.** A shared file called `Compute()` and bound to `Alpha.Service.Compute` in one project and `Beta.Service.Compute` in another. The preview previously missed that applying Alpha's rename changed the second project's binding to `Beta.Service.Calculate` and still compiled. Rename validation now compares bindings in affected project contexts before and after applying the physical patch. Regression tests cover both method and property rebinding. [Binding validation](src/CSharpMcp.Server/Analysis/RoslynAnalysisService.Preview.cs#L226) · [Linked rename regression](tests/CSharpMcp.Server.Tests/RefactorPreviewReliabilityTests.cs#L608)

### Activating a conditional external project reference can leave the workspace stale

**Fixed.** A project's `ProjectReference` used a property-expanded sibling path and an `Exists(...)` condition. Creating the sibling project previously left the cache stale until the original project changed. The cache now stamps the evaluated reference path while it is absent and reloads when the file appears. Regression tests cover a condition on the reference and an imported item-group condition. [Evaluated inputs](src/CSharpMcp.Server/Workspace/EvaluatedProjectImports.cs#L82) · [Conditional reference regression](tests/CSharpMcp.Server.Tests/WorkspaceReliabilityTests.cs#L840)

## P2 · Resolved

The full `scripts/Test-CSharpMcp.ps1` verification passed all 186 .NET tests, including 24 added cases. The installer definition compiled locally and the SDK host-selection fixture passed. The clean-profile installer smoke test is configured in CI and was outside the local run.

### JSON API comparisons miss public delegate signature changes

**Fixed.** JSON baselines now record public delegate return types, parameter types, and passing modes. Legacy baselines continue to compare the fields they captured. Regressions change the return type, parameter type, and parameter passing mode independently. [Regression coverage](tests/CSharpMcp.Server.Tests/RoslynToolReliabilityTests.cs#L1051)

### A project-scoped API comparison reports other projects' APIs as removed

**Fixed.** The API comparison now scopes both sides to the selected project and its assemblies. A regression selects project A from an unchanged two-project baseline and checks the scoped totals and empty change set. [Regression coverage](tests/CSharpMcp.Server.Tests/RoslynToolReliabilityTests.cs#L1070)

### The conditional matrix cannot preserve the evaluated build's defines

**Fixed.** Set `includeEvaluatedSymbols` to keep the evaluated build's defines and add each explicit symbol set. The regression exercises Debug and Release with configuration, framework, project, and explicit symbols. [Regression coverage](tests/CSharpMcp.Server.Tests/RoslynToolReliabilityTests.cs#L1089)

### Persisting trust can discard valid roots when one entry is malformed

**Fixed.** Persistent grants and revocations now fail on malformed content and preserve the original bytes. The regression checks both mutations and session trust. [Regression coverage](tests/CSharpMcp.Server.Tests/RoslynAnalysisServiceTests.cs#L1109)

### A context bundle can return sections from another workspace snapshot

**Fixed.** Each section uses the snapshot captured for the bundle. The regression forces watcher activation during the first load and checks that every section has the bundle's timestamp. [Regression coverage](tests/CSharpMcp.Server.Tests/RoslynToolReliabilityTests.cs#L1122)

### Dependency metadata includes inactive packages and can miss imported frameworks

**Fixed.** Overview and dependency results use framework and package metadata from the evaluated workspace. The regression checks an imported framework property and a package in an inactive item group. [Regression coverage](tests/CSharpMcp.Server.Tests/RoslynToolReliabilityTests.cs#L1144)

### Namespace dependency queries omit base-type references from top-level declarations

**Fixed.** Namespace edges attribute base-type and interface references to the declared type. The regression checks both links in a top-level class header. [Regression coverage](tests/CSharpMcp.Server.Tests/RoslynToolReliabilityTests.cs#L1180)

### Extension discovery recommends methods from unrelated projects

**Fixed.** Extension discovery uses the receiver project's compilation and checks accessibility. The regression includes a referenced extension, an inaccessible extension, and an extension from an unrelated project. [Regression coverage](tests/CSharpMcp.Server.Tests/RoslynToolReliabilityTests.cs#L1195)

### A stale client shim on PATH can block registration and cleanup

**Fixed.** Registration and removal try the next client after a confirmed launch failure or missing npm entry point. The installer fixture checks both failure modes and exercises registration and cleanup through fallback installations. [Regression coverage](scripts/Test-InstallerAssets.ps1)

### Setup can request an SDK download when a compatible host is already on PATH

**Fixed.** Setup probes distinct SDK hosts in order until one satisfies the SDK policy. A compiled Inno Setup fixture checks an incompatible PATH entry followed by a compatible host. [Regression coverage](scripts/Test-InstallerAssets.ps1#L152)

### CI gates installer compilation on a release build

**Fixed.** The read-only verification job compiles and smoke-tests the installer on pull requests and pushes to main. The release contract test checks the triggers and the unconditional package check. GitHub lists Inno Setup on the Windows Server 2025 runner. [Regression coverage](scripts/Test-ReleaseWorkflow.ps1) · [Windows runner inventory](https://github.com/actions/runner-images/blob/main/images/windows/Windows2025-Readme.md)

### Reference classification reports some reads as writes

**Fixed.** The reference classifier uses the bound operation to identify writes and distinguish receivers and index arguments from targets. The regression exercises reads, direct assignments, increments, and ref/out arguments through both reference and impact queries. [Regression coverage](tests/CSharpMcp.Server.Tests/SemanticReliabilityTests.cs#L235)

### Type usage labels method bodies as API exposure or dependency injection

**Fixed.** Type usage identifies exposed signature positions and bound registration type arguments. The regression contrasts public and private signatures, an internal containing type, ordinary method bodies, a collection call, and a registration. [Regression coverage](tests/CSharpMcp.Server.Tests/SemanticReliabilityTests.cs#L273)

### Call graphs can lose a branch when local functions share a name

**Fixed.** Call traversal tracks compiler symbols. Local-function IDs distinguish declaration positions and owners and can be queried again. The regression checks both branches and resolves each returned ID. [Regression coverage](tests/CSharpMcp.Server.Tests/SemanticReliabilityTests.cs#L310)

### Inherited attributes ignore closer single-use declarations

**Fixed.** Inheritance honors the nearest single-use application and preserves cumulative multi-use applications. Regressions cover derived classes and overriding methods. [Regression coverage](tests/CSharpMcp.Server.Tests/SemanticReliabilityTests.cs#L341)

### Construction options omit required members declared by base types

**Fixed.** Construction options report inherited requirements, use the most-derived required override, and show each constructor's remaining requirements after `SetsRequiredMembers`. The regression checks an ordinary constructor and an annotated one. [Regression coverage](tests/CSharpMcp.Server.Tests/SemanticReliabilityTests.cs#L364)

### Signature-only source requests can include complete type bodies

**Fixed.** Signature-only excerpts stop before type and expression bodies. The regression checks a class, a positional record, a semicolon record, and an expression-bodied constructor. [Regression coverage](tests/CSharpMcp.Server.Tests/SemanticReliabilityTests.cs#L393)

### Test impact can exhaust its reference scan and still report a complete result

**Fixed.** Test impact reports when a per-symbol reference limit omits results, even with an empty test list. The regression checks the exact cap and the first reference beyond it. [Regression coverage](tests/CSharpMcp.Server.Tests/SemanticReliabilityTests.cs#L411)

### Test-project classification ignores evaluated MSBuild properties

**Fixed.** Classification uses evaluated test properties and active package references. The regression checks a test property supplied by an import and an inactive test package in a production project. [Regression coverage](tests/CSharpMcp.Server.Tests/RoslynToolReliabilityTests.cs#L1144)

## P3 · Resolved

The final `scripts/Test-CSharpMcp.ps1` run passed all 197 .NET tests, including 11 new cases. A focused run passed with `CSHARPMCP_TOOL_GROUPS=all` in the parent environment. A compiled installer supplied the product version for a local startup check, which also verified that a mismatched version is rejected.

### The last generator-inventory page can still report truncation

**Fixed.** The cursor and `truncated` flag now use the number of documents remaining after the current page. The regression checks first-page continuation and final-page completion. [Generator pagination regression](tests/CSharpMcp.Server.Tests/RoslynToolReliabilityTests.cs#L1222)

### Call and reference queries can claim truncation when all matches fit

**Fixed.** Call hierarchy looks for an additional edge within the requested depth, and reference queries count only declarations admitted by the role filter. Regressions cover exact limits, omitted edges, and filtered declarations. [Call hierarchy regression](tests/CSharpMcp.Server.Tests/RoslynToolReliabilityTests.cs#L1258) · [Reference filter regression](tests/CSharpMcp.Server.Tests/RoslynToolReliabilityTests.cs#L1282)

### JSON API comparisons omit public constants and optional defaults

**Fixed.** The API surface captures typed values and reports constant and optional-default changes separately from signature changes. The regression covers numeric and null values, signed zero, and baselines created before the values were recorded. [API value regression](tests/CSharpMcp.Server.Tests/RoslynToolReliabilityTests.cs#L1292)

### MCP initialization reports a fixed release version

**Fixed.** Initialization uses the server assembly's build version, with the repository `VERSION` file supplying the default. The stdio test compares protocol and assembly versions, and the installer smoke check compares the reported version with the installer's product metadata. [Stdio version regression](tests/CSharpMcp.Server.Tests/McpProtocolIntegrationTests.cs#L319) · [Installer startup check](scripts/Test-InstallerPackage.ps1#L29)

### The diagnostics-delta test waits a fixed time for a watcher event

**Fixed.** The test polls the workspace under a deadline until the edited declaration appears, then requests the delta and checks the introduced compiler error. [Diagnostics-delta regression](tests/CSharpMcp.Server.Tests/RoslynAnalysisServiceTests.cs#L574)

### The default-catalog integration test inherits the shell's tool profile

**Fixed.** The default-catalog fixture gives the child an explicit default profile. It passed with `CSHARPMCP_TOOL_GROUPS=all` in the parent, and the separate all-profile fixture still verified the optional tools. [Default-profile regression](tests/CSharpMcp.Server.Tests/McpProtocolIntegrationTests.cs#L319) · [All-profile fixture](tests/CSharpMcp.Server.Tests/McpProtocolIntegrationTests.cs#L96)

## Review coverage and verification

The scan covered all 158 tracked files, including the previous report. The focused run used temporary workspaces and inspected tool outputs, compiler bindings, and build results.

| Area | Files | Review focus |
| --- | ---: | --- |
| Server code and project | 23 | Startup, protocol contracts, workspace lifetime and refresh, symbol binding, analysis, refactor previews, diagnostics, and pagination |
| .NET tests and project | 10 | Fixtures, environment isolation, timeouts, process lifecycle, tool coverage, and regressions |
| PowerShell scripts | 11 | Build, install, client discovery, registration ownership, recovery, release publishing, and validation |
| Inno Setup and GitHub Actions | 2 | SDK prerequisite, packaged files, post-install hooks, CI and release gates |
| Canonical skills and manifests | 68 | Frontmatter, tool names, dependencies, and invocation guidance |
| Claude adapters | 34 | Frontmatter, canonical references, and tool names |
| Repository docs, build configuration, and prior report | 10 | Solution and dependency settings, SDK pin, build tooling, README, and previous findings |
| **Total** | **158** | |

At the review baseline, `scripts/Test-CSharpMcp.ps1` passed with installer asset checks in PowerShell and Windows PowerShell, release and skill contract checks, a clean analyzer and build pass, and all 158 .NET tests. The targeted all-profile run returned 34 tools where the default-catalog fixture expected 32. Live release publishing and a clean-profile installer run were outside this review.

### Findings addressed since the prior report

Revision `be9fb0b` adds pull-request and same-version repository verification, watches external `ProjectReference` globs, flags new abstract members on existing JSON-baseline contracts as breaking, and projects signature edits into linked project contexts. The first two findings in this report cover separate linked rename and inactive project-reference cases. [Verification job](.github/workflows/publish-installer.yml#L14) · [Project-reference globs](src/CSharpMcp.Server/Workspace/EvaluatedProjectImports.cs#L101) · [Abstract additions](src/CSharpMcp.Server/Analysis/RoslynAnalysisService.Advanced.cs#L135) · [Linked signature regression](tests/CSharpMcp.Server.Tests/RefactorPreviewReliabilityTests.cs#L652)
