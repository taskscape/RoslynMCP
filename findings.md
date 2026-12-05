# RoslynMCP reliability findings

Review baseline `a7e2b0f` on Windows with .NET SDK 10.0.303. Each finding identifies the affected behavior, the evidence available, and a focused regression check.

## High priority

### Signature previews can approve a patch that breaks another project

**Reproduced over MCP.** Two projects compiled one linked file under different symbols. Its shared call bound to `Alpha.Service.Compute` in one project and `Beta.Service.Compute` in the other. Adding a parameter to the Alpha method returned `hasPotentialConflict=false` and no introduced diagnostics. Applying the returned edits to the temporary shared file caused `CS1739` in Beta because its method has no parameter named `extra`.

The preview validates the in-memory changes in edited projects and their dependents. It emits edits for a physical file without first applying that final patch to every project that compiles the file. Build the final physical edits into each linked document's context before checking bindings and compiler diagnostics. Test linked projects without a project-reference edge between them. [Diagnostic scope](src/CSharpMcp.Server/Analysis/RoslynAnalysisService.Preview.cs#L410) · [Physical edit grouping](src/CSharpMcp.Server/Analysis/RoslynAnalysisService.Preview.cs#L947) · [Existing linked rename test](tests/CSharpMcp.Server.Tests/RefactorPreviewReliabilityTests.cs#L532)

### External project references can remain missing from a cached workspace

**Reproduced over MCP.** An SDK-style project used `ProjectReference` with an external wildcard. With an empty match set, the initial health check returned one project and one load. Adding and restoring a matching project outside the workspace kept the cache at one project and one load. A subsequent edit to an existing source file caused a reload and the health check reported two projects with zero load diagnostics. Dependency and symbol queries can therefore omit a newly added project indefinitely while the original workspace stays quiet.

The pre-load graph walk handles literal `ProjectReference` paths. Evaluated glob monitoring includes `Compile` and `AdditionalFiles`, so a new match for an external `ProjectReference` wildcard has no watcher or stamp when no existing project brings that directory into scope. Track the evaluated reference globs and test the transition from zero matches to one. [Declared references](src/CSharpMcp.Server/Workspace/SolutionWorkspaceCache.cs#L546) · [Evaluated globs](src/CSharpMcp.Server/Workspace/EvaluatedProjectImports.cs#L81) · [Watch roots](src/CSharpMcp.Server/Workspace/SolutionWorkspaceCache.cs#L578)

### Ordinary changes can skip verification in GitHub Actions

**Verified by workflow inspection.** The only tracked workflow runs on pushes to `main` and manual dispatch. The release script returns `skip` when the current version already has both uploaded assets. In that case the workflow skips the build step, which is the only step that runs the repository verification script. Consequently, PRs and ordinary changes under an already published version lack a repository-defined CI run of the build, analyzers, and tests. Separate CI verification from the publish decision and exercise both an unchanged-version push and a pull request. [Workflow triggers](.github/workflows/publish-installer.yml#L3) · [Build gate](.github/workflows/publish-installer.yml#L57) · [Skip decision](scripts/Publish-InstallerRelease.ps1#L104) · [Build verification](scripts/Build-Installer.ps1#L123)

### JSON API comparisons label new abstract contract members as non-breaking

**Reproduced over MCP.** A JSON baseline contained an interface with one method. Adding a second abstract method to the existing interface returned `added / NonBreaking`, even though existing implementers must now implement it. The structured comparison assigns this severity to every addition. Distinguish added obligations on existing contracts from compatible additions such as default interface implementations and members on newly added types. Add cases for interfaces and abstract base classes. [Addition classification](src/CSharpMcp.Server/Analysis/RoslynAnalysisService.Advanced.cs#L121) · [Stored abstract modifier](src/CSharpMcp.Server/Analysis/RoslynAnalysisService.Advanced.cs#L650)

## Medium priority

### Persisting trust can overwrite every previous root after one malformed entry

**Reproduced against the trust store.** A temporary file held a valid root and a root containing an invalid character. A persistent grant returned `Persisted=true` and replaced the file with a single entry, dropping the prior valid root. The mutation path passes `requireAvailable: true`, but the exception handler still converts malformed content into an empty set. Keep the existing file when a mutation cannot parse it and report a repairable error. Extend the malformed-store test to check that a persistent grant leaves the original bytes intact. [Read and mutation paths](src/CSharpMcp.Server/Workspace/SolutionTrustStore.cs#L147) · [Existing malformed-store test](tests/CSharpMcp.Server.Tests/RoslynAnalysisServiceTests.cs#L1094)

### An unusable PATH entry prevents trying an installed CLI

**Verified by control-flow inspection.** Command discovery returns the first application or script on PATH before checking Windows install locations. Registration retries the selected command, and uninstall also reuses it. If an old npm shim remains on PATH after its target was moved or deleted, both operations can fail even with a working native installation. Distinguish a launch failure or positively identified broken shim from a client lookup that ran and returned an ambiguous result. Add a fixture with a broken PATH shim and a working default installation. [Command selection](scripts/CSharpMcpClientRegistration.ps1#L1) · [Registration retry](scripts/Register-CSharpMcpClients.ps1#L105) · [Uninstall retry](scripts/Unregister-CSharpMcpClients.ps1#L26)

### Setup can request an SDK download when a compatible host is already on PATH

**Verified by source inspection.** After checking two fixed install locations, the SDK prerequisite resolves a single `dotnet.exe` with `FileSearch` and probes it once. A runtime-only or incompatible host early on PATH can hide a compatible SDK in a later directory. Setup can request an unnecessary download and elevation, or stop on an offline machine. Probe each distinct host in search order as startup already does on Windows. Cover an earlier incompatible host followed by a compatible private SDK. [Setup SDK selection](installer/CSharpMCP.iss#L228) · [Runtime SDK selection](src/CSharpMcp.Server/Infrastructure/MsBuildBootstrap.cs#L74)

### Reference classification can report ordinary reads as mutations

**Reproduced over MCP.** A `readwrite` query returned the field read in `!enabled`. A `write` query returned the index read in `values[index] = 3`. The classifier treats every prefix or postfix unary expression as `readwrite` and classifies any reference inside an assignment target as a mutation of that symbol. This affects both `find_references` and the reference sections of `affected_symbols`. Classify the bound operation at the reference and test negation, increment, index arguments, and receiver references separately. [Reference classification](src/CSharpMcp.Server/Analysis/RoslynAnalysisService.cs#L1281) · [Impact caller](src/CSharpMcp.Server/Analysis/RoslynAnalysisService.cs#L848)

### Type usage can label implementation references as API exposure or DI

**Reproduced over MCP.** The tool labelled `typeof(Service)` inside a private method body as `api-signature` and the same expression passed to `List<Type>.Add` as `di-registration-candidate`. The classifier checks for a method ancestor or the text `Add`, without inspecting the signature span or binding the called method. Check signature spans, effective accessibility, and argument binding. Add cases for private method bodies and collection calls next to genuine registration and public signature cases. [Type classification](src/CSharpMcp.Server/Analysis/RoslynAnalysisService.cs#L1340)

### A call graph can lose a branch when local functions share a name

**Reproduced over MCP.** Two methods each declared and called a local function named `Local`. The first local function called `One` and the second called `Two`. Querying their common caller produced two edges to the same reported ID, `M:Audit.Case.Local`, and the graph omitted the call to `Two`. Traversal keys its visited set by documentation ID, which collides for these two symbols. Use symbol identity within one graph and include the owning method and declaration location in the reported identity for local functions. [Graph traversal](src/CSharpMcp.Server/Analysis/RoslynAnalysisService.cs#L225) · [Visited set](src/CSharpMcp.Server/Analysis/RoslynAnalysisService.cs#L1399) · [Displayed identity](src/CSharpMcp.Server/Analysis/SymbolResolver.cs#L119)

### Inherited attributes ignore closer declarations

**Reproduced over MCP.** With an inherited attribute whose `AllowMultiple` value was false, the derived class declared its own value. The tool still reported it as inheriting the base value and reported both inherited values for the grandchild. The propagation loop tests `Inherited` and visits all descendants of every direct application. Resolve effective applications per target so the nearest single-use application wins. Keep a multi-use fixture to confirm cumulative inheritance still works. [Propagation loop](src/CSharpMcp.Server/Analysis/RoslynAnalysisService.Development.cs#L282) · [Attribute-usage check](src/CSharpMcp.Server/Analysis/RoslynAnalysisService.Development.cs#L370)

### Construction options omit required members declared by base types

**Reproduced over MCP.** A base class had a required `Name` property. Its derived class used an ordinary constructor and the tool returned an empty `requiredMembers` list. The lookup only enumerates members declared on the selected type. Include inherited required members and account for overrides and constructors marked `SetsRequiredMembers`. Use a derived-class fixture that cannot be constructed without setting a base property. [Required-member collection](src/CSharpMcp.Server/Analysis/RoslynAnalysisService.Development.cs#L540)

### Signature-only source requests can include complete type bodies

**Reproduced over MCP.** A class query with `includeBody=false` returned a method implementation from the class body. The signature-span helper recognizes some member bodies and falls back to the full span for types and several other declaration kinds. This can consume the text budget with implementation text. Compute declaration prefixes for supported syntax kinds and test type, record, and expression-bodied member declarations. [Source option](src/CSharpMcp.Server/Tools/RoslynTools.cs#L589) · [Signature span](src/CSharpMcp.Server/Analysis/RoslynAnalysisService.Development.cs#L620)

### Context bundle sections can describe different workspace snapshots

**Concurrency risk from source inspection.** The bundle captures a snapshot for its outer metadata and then calls independent public analysis methods for its sections. Those methods reacquire the cache entry. If a file change triggers a reload between sections, their symbols and locations can come from different evaluations while the bundle reports the original load time and diagnostics. Pass the original snapshot into the section queries and add a test that invalidates the workspace between two sections. [Bundle orchestration](src/CSharpMcp.Server/Analysis/RoslynAnalysisService.Advanced.cs#L526) · [Section snapshot lookup](src/CSharpMcp.Server/Analysis/RoslynAnalysisService.cs#L86) · [Cache reload decision](src/CSharpMcp.Server/Workspace/SolutionWorkspaceCache.cs#L367)

### Test impact can silently stop scanning references before it reaches any tests

**Verified by source inspection.** For each symbol, the traversal checks at most 2,000 reference locations and never records whether it reached that cap. If those locations are in production code and a test lies later in the reference stream, the result can be empty, with `truncated=false` after the queue drains. Count one look-ahead location and propagate caps to the result, so consumers can tell an incomplete scan from an empty impact set. Add a fixture where a qualifying caller appears beyond the reference cap. [Reference cap](src/CSharpMcp.Server/Analysis/RoslynAnalysisService.Preview.cs#L1256) · [Result metadata](src/CSharpMcp.Server/Analysis/RoslynAnalysisService.Preview.cs#L1303)

### Test-project classification uses unevaluated project XML

**Verified by source inspection.** The detector reads literal properties and package references directly from the project file. A project with `IsTestProject=true` set by imported build files can be treated as production whenever its name and direct package references fail the heuristics. It can also be classified as a test because a test package is present under a condition that is false for the selected configuration. The same classification affects test impact, unused symbols, reference kinds, and API enumeration. Prefer the evaluated test-project property and use name heuristics only when that evaluation is unavailable. Test an imported property and a package under a false condition. [Project classification](src/CSharpMcp.Server/Analysis/RoslynAnalysisService.MethodAudit.cs#L669) · [Test impact](src/CSharpMcp.Server/Analysis/RoslynAnalysisService.Preview.cs#L1269) · [API filtering](src/CSharpMcp.Server/Analysis/RoslynAnalysisService.Advanced.cs#L49)

## Low priority

### MCP initialization reports a fixed release version

**Observed over MCP.** The current build initialized with `serverInfo.version` set to `2.0.0`, while the repository release version is `2.5.0`. Setup passes the release version to the build, but the protocol reply uses a string literal. Clients and support logs can identify the wrong release. Use the build's version metadata and assert agreement in the installed-server startup test. [Protocol version field](src/CSharpMcp.Server/Program.cs#L47) · [Build version](scripts/Build-Installer.ps1#L142) · [Package startup assertion](scripts/Test-InstallerPackage.ps1#L68)

### The diagnostics-delta test waits a fixed time for a watcher event

**Flake risk from test inspection.** The test appends broken source, sleeps for 500 ms, and asserts against the next diagnostics-delta response. A busy runner can deliver the workspace watcher event after that sleep. The normal cache path only stamps source documents that are outside watcher coverage, so this fixture depends on event delivery. Wait for a bounded, observable cache reload before collecting the delta, as the lifecycle tests do for watcher-dependent assertions. [Fixed wait](tests/CSharpMcp.Server.Tests/RoslynAnalysisServiceTests.cs#L573) · [Source monitoring](src/CSharpMcp.Server/Workspace/SolutionWorkspaceCache.cs#L687) · [Bounded polling helper](tests/CSharpMcp.Server.Tests/WorkspaceReliabilityTests.cs#L911)

### Default-catalog integration test inherits the developer's feature profile

**Reproduced in the test runner.** `StdioClientNegotiatesMcp2AndReceivesStructuredTools` passed with `CSHARPMCP_TOOL_GROUPS` unset. Setting it to `all` failed at the catalog-size assertion, with 34 tools where it expected 32. The fixture only overrides the log directory, so a valid setting in the shell changes the child's catalog. Give default-profile fixtures an explicit feature setting and preserve the separate all-profile fixture. [Child environment and assertion](tests/CSharpMcp.Server.Tests/McpProtocolIntegrationTests.cs#L322) · [Profile selection](src/CSharpMcp.Server/Tools/ToolCatalogProfile.cs#L25)

### Some queries claim truncation when their complete result fits

**Reproduced over MCP.** A one-edge call graph queried with depth one and a one-result limit reported `truncated=true`. The pending node was already at the depth limit. A filtered reference query reported truncation even though it returned every matching reference; the calculation counted the declaration because `includeDeclarations=true`, even though the role filter excluded declarations. A caller cannot reliably decide whether to increase the limit. Test exact-limit responses and only set the flag when a matching result was omitted. [Call graph result](src/CSharpMcp.Server/Analysis/RoslynAnalysisService.cs#L287) · [Reference filter and result](src/CSharpMcp.Server/Analysis/RoslynAnalysisService.cs#L164)

## Review coverage

The tracked-file inventory contains 157 files. The audit combined a text scan across the inventory, code-path review, the repository verification suite, and focused experiments using temporary workspaces and state files.

| Area | Files | Review focus |
| --- | ---: | --- |
| Server code and project | 23 | Startup, tool contracts, workspace lifetimes, file invalidation, symbol resolution, semantic classifiers, previews, diagnostics, and result bounds |
| .NET tests and project | 10 | Fixture isolation, timing, process cleanup, catalog coverage, and regression cases |
| PowerShell scripts | 11 | Build, installer smoke and assets, client discovery, registration ownership, recovery, release publishing, and skill validation |
| Inno Setup and CI workflow | 2 | SDK prerequisite, packaged files, post-install and uninstall hooks, and verification gates |
| Canonical skills and manifests | 68 | Tool names, metadata, invocation guidance, and coverage against the catalog |
| Claude adapters | 34 | Canonical references, frontmatter, and tool names |
| Repository docs and build configuration | 9 | Solution and project settings, pinned SDK and packages, release version, build tool manifest, and local documentation links |
| **Total** | **157** | |

`scripts/Test-CSharpMcp.ps1` passed with installer asset, release, and skill contract checks followed by all 153 .NET tests. All 34 advertised tools had matching skill assets and test coverage markers. The focused feature-profile run intentionally changed one process environment setting and reproduced the failure described above. Installer execution in a clean Windows profile and live release publishing were outside this verification run.
