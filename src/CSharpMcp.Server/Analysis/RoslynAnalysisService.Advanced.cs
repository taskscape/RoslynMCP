using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CSharpMcp.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Serilog;

namespace CSharpMcp.Analysis;

/// <summary>
/// Provides API compatibility, region flow, architecture, stack-trace, and context-bundle analysis.
/// </summary>
internal sealed partial class RoslynAnalysisService
{
    private static readonly JsonSerializerOptions ApiJsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly Regex StackFramePattern = new(
        @"\bat\s+(?<symbol>[^\r\n]+?)(?:\s+in\s+(?<file>.*?):line\s+(?<line>\d+))?\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));
    private static readonly Regex LocalFunctionStackPattern = new(
        @"^(?<type>.+?)(?:[.+]<>c__DisplayClass\d+_\d+)?(?:[.+]<|\.)<(?<owner><[^>]+>\$|[^<>]+)>g__(?<method>[^|]+)\|\d+(?:_\d+)?(?:>d(?:__\d+)?\.MoveNext)?(?:\[[^\r\n]*\])?(?<signature>\([^\r\n]*\))?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));
    private static readonly SymbolDisplayFormat StackTypeFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters);
    private static readonly SymbolDisplayFormat ShortStackTypeFormat = new(
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters);
    private static readonly SymbolDisplayFormat StackDeclaringTypeFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces);

    /// <summary>
    /// Returns a deterministic public API surface and optionally compares it with JSON or assembly baseline data.
    /// </summary>
    public async Task<object> GetApiCompatibilityAsync(
        string workspacePath,
        string? projectName,
        string? baselinePath,
        bool includeCurrentSurface,
        string? cursor,
        int maxResults,
        CancellationToken cancellationToken)
    {
        var snapshot = await workspaceCache.GetSnapshotAsync(workspacePath, cancellationToken).ConfigureAwait(false);
        var projects = SelectProjects(snapshot.Solution, projectName).Where(project => !IsTestProject(snapshot, project)).ToArray();
        List<ApiSurfaceItem> current;
        IReadOnlyList<ApiSurfaceItem>? baseline = null;
        OfficialApiCompatResult? officialApiCompat = null;
        if (!string.IsNullOrWhiteSpace(baselinePath) &&
            Path.GetExtension(baselinePath).Equals(".dll", StringComparison.OrdinalIgnoreCase))
        {
            if (projects.Length != 1)
            {
                throw new ArgumentException("A DLL baseline requires projectName to select exactly one current project.", nameof(projectName));
            }

            (officialApiCompat, baseline, current) = await CompareDllApiAsync(
                projects[0], Path.GetFullPath(baselinePath), maxResults, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            current = [];
            foreach (var project in projects)
            {
                var compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
                if (compilation is not null)
                {
                    CollectPublicApi(compilation.Assembly.GlobalNamespace, project.Name, sourceOnly: true, current);
                }
            }

            if (!string.IsNullOrWhiteSpace(baselinePath))
            {
                baseline = await ReadApiBaselineAsync(baselinePath, cancellationToken).ConfigureAwait(false);
            }
        }

        current = current.DistinctBy(GetApiSurfaceKey)
            .OrderBy(item => item.Id, StringComparer.Ordinal)
            .ThenBy(item => item.Project, StringComparer.Ordinal)
            .ThenBy(item => item.AssemblyName, StringComparer.Ordinal)
            .ToList();
        var limit = BoundLimit(maxResults);
        var changes = new List<object>();
        int? baselineApiCount = null;
        if (baseline is not null)
        {
            var currentById = current.ToDictionary(GetApiSurfaceKey);
            var baselineById = new Dictionary<(string Project, string? AssemblyName, string Id), ApiSurfaceItem>();
            var assembliesByProject = projects.GroupBy(project => project.Name, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Select(project => project.AssemblyName).Distinct(StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);
            foreach (var item in baseline)
            {
                var matchingProject = officialApiCompat is not null ||
                    string.IsNullOrEmpty(item.Project) && projects.Length == 1
                        ? projects[0].Name
                        : item.Project ?? string.Empty;
                var matchingAssembly = officialApiCompat is not null ? projects[0].AssemblyName : item.AssemblyName;
                if (!string.IsNullOrWhiteSpace(projectName) &&
                    (!assembliesByProject.TryGetValue(matchingProject, out var selectedAssemblies) ||
                     matchingAssembly is not null && !selectedAssemblies.Contains(matchingAssembly, StringComparer.Ordinal)))
                {
                    continue;
                }

                if (matchingAssembly is null && assembliesByProject.TryGetValue(matchingProject, out var assemblyNames))
                {
                    if (assemblyNames.Length > 1)
                    {
                        throw new ArgumentException($"The baseline project '{matchingProject}' matches multiple assemblies. Regenerate its surface with assembly names.", nameof(baselinePath));
                    }

                    matchingAssembly = assemblyNames.SingleOrDefault();
                }

                baselineById.TryAdd((matchingProject, matchingAssembly, item.Id), item);
            }

            baselineApiCount = baselineById.Count;
            foreach (var (_, item) in baselineById.Where(entry => !currentById.ContainsKey(entry.Key)))
            {
                changes.Add(new { severity = "Breaking", change = "removed", baseline = item, current = (ApiSurfaceItem?)null });
            }

            foreach (var item in current)
            {
                if (!baselineById.TryGetValue(GetApiSurfaceKey(item), out var previous))
                {
                    var requiresImplementation = item.AbstractMemberContainingTypeId is { } containingTypeId &&
                        baselineById.ContainsKey((item.Project, item.AssemblyName, containingTypeId));
                    changes.Add(new
                    {
                        severity = requiresImplementation ? "Breaking" : "NonBreaking",
                        change = "added",
                        baseline = (ApiSurfaceItem?)null,
                        current = item
                    });
                }
                else if (!previous.Kind.Equals(item.Kind, StringComparison.Ordinal) ||
                    AccessibilityRank(item.Accessibility) < AccessibilityRank(previous.Accessibility) ||
                    !string.Equals(previous.ContractFingerprint, item.ContractFingerprint, StringComparison.Ordinal) ||
                    !string.Equals(previous.Signature, item.Signature, StringComparison.Ordinal) ||
                    previous.MemberContract is { } previousContract && item.MemberContract is { } currentContract &&
                        !JsonElement.DeepEquals(previousContract, currentContract) ||
                    previous.DelegateSignature is { } previousDelegate &&
                        (item.DelegateSignature is not { } currentDelegate || !JsonElement.DeepEquals(previousDelegate, currentDelegate)))
                {
                    changes.Add(new { severity = "Breaking", change = "contract-changed", baseline = previous, current = item });
                }
                else if (previous.ConstantValue is { } constant && constant != item.ConstantValue)
                {
                    changes.Add(new { severity = "NonBreaking", change = "constant-value-changed", baseline = previous, current = item });
                }
                else if (previous.OptionalParameterDefaults is { } defaults &&
                         !defaults.SequenceEqual(item.OptionalParameterDefaults ?? []))
                {
                    changes.Add(new { severity = "NonBreaking", change = "optional-default-changed", baseline = previous, current = item });
                }
            }
        }

        var orderedChanges = changes.OrderBy(change =>
                ((string)change.GetType().GetProperty("severity")!.GetValue(change)!).Equals("Breaking", StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(change => change.GetType().GetProperty("change")!.GetValue(change)?.ToString(), StringComparer.Ordinal)
            .ToArray();
        var baselineVersion = !string.IsNullOrWhiteSpace(baselinePath) && File.Exists(baselinePath)
            ? $"{File.GetLastWriteTimeUtc(baselinePath).Ticks}:{new FileInfo(baselinePath).Length}"
            : "none";
        var cursorFingerprint = $"{snapshot.LoadedAt.UtcTicks}:{projectName}:{baselinePath}:{baselineVersion}:{includeCurrentSurface}";
        var pageOffset = ParseCursor(cursor, "api-compatibility", cursorFingerprint);
        var pageTotal = baseline is null ? (includeCurrentSurface ? current.Count : 0) : orderedChanges.Length;
        var pageReturned = Math.Min(limit, Math.Max(0, pageTotal - pageOffset));
        var data = new
        {
            projects = projects.Select(project => project.Name).ToArray(),
            currentApiCount = current.Count,
            baselinePath,
            baselineApiCount,
            changes = baseline is null ? [] : orderedChanges.Skip(pageOffset).Take(limit).ToArray(),
            counts = new
            {
                breaking = orderedChanges.Count(change =>
                    ((string)change.GetType().GetProperty("severity")!.GetValue(change)!).Equals("Breaking", StringComparison.Ordinal)),
                nonBreaking = orderedChanges.Count(change =>
                    ((string)change.GetType().GetProperty("severity")!.GetValue(change)!).Equals("NonBreaking", StringComparison.Ordinal))
            },
            currentSurface = includeCurrentSurface
                ? current.Skip(baseline is null ? pageOffset : 0).Take(limit).ToArray()
                : null,
            pageOffset,
            pagedSection = baseline is null ? (includeCurrentSurface ? "currentSurface" : "none") : "changes",
            nextCursor = pageOffset + pageReturned < pageTotal
                ? CreateCursor("api-compatibility", cursorFingerprint, pageOffset + pageReturned)
                : null,
            officialApiCompat,
            compatibilityEngine = officialApiCompat is null ? "structured-surface" : "Microsoft.DotNet.ApiCompat.Tool",
            baselineFormat = "JSON baselines use the structured surface comparison. Regenerate older JSON baselines that omitted implicit class constructors, constant values, or optional defaults. Constant and optional-default changes can affect recompiled callers and are reported separately from signature changes. DLL baselines additionally run Microsoft's official ApiCompat rules against an emitted current assembly."
        };
        return Wrap(data, pageReturned, pageOffset + pageReturned < pageTotal, snapshot);
    }

    /// <summary>
    /// Runs Roslyn data-flow and/or control-flow analysis over a contiguous statement range.
    /// </summary>
    public async Task<object> GetRegionFlowAsync(
        string workspacePath,
        string documentPath,
        int startLine,
        int startColumn,
        int endLine,
        int endColumn,
        string kind,
        string? projectName,
        CancellationToken cancellationToken)
    {
        var normalizedKind = kind.Trim().ToLowerInvariant();
        if (normalizedKind is not ("data" or "control" or "both"))
        {
            throw new ArgumentException("kind must be data, control, or both.", nameof(kind));
        }

        var snapshot = await workspaceCache.GetSnapshotAsync(workspacePath, cancellationToken).ConfigureAwait(false);
        var document = FindDocument(SelectProjects(snapshot.Solution, projectName), documentPath);
        var (model, root, start) = await GetSemanticPositionAsync(document, startLine, startColumn, cancellationToken).ConfigureAwait(false);
        var (_, _, end) = await GetSemanticPositionAsync(document, endLine, endColumn, cancellationToken).ConfigureAwait(false);
        if (end < start)
        {
            throw new ArgumentException("The end position must not precede the start position.");
        }

        // The end coordinate is exclusive for ranges and selects the current token for a caret.
        var lastPosition = end > start ? end - 1 : end;
        var firstToken = root.FindToken(start);
        if (firstToken.Span.End <= start)
        {
            firstToken = firstToken.GetNextToken();
        }

        var lastToken = root.FindToken(lastPosition);
        if (lastToken.SpanStart > lastPosition || lastToken.IsKind(SyntaxKind.EndOfFileToken))
        {
            lastToken = lastToken.GetPreviousToken();
        }

        var first = FindRegionStatement(firstToken);
        var last = FindRegionStatement(lastToken);
        if (first is null || last is null || firstToken.SpanStart > lastToken.SpanStart || first.Parent != last.Parent)
        {
            throw new ArgumentException("The requested range must select contiguous statements in one block or switch section.");
        }

        var statements = first.Parent is BlockSyntax block ? block.Statements : ((SwitchSectionSyntax)first.Parent!).Statements;
        var statementCount = statements.IndexOf(last) - statements.IndexOf(first) + 1;
        var dataFlow = normalizedKind is "data" or "both" ? model.AnalyzeDataFlow(first, last) : null;
        var controlFlow = normalizedKind is "control" or "both" ? model.AnalyzeControlFlow(first, last) : null;
        var data = new
        {
            document = document.FilePath,
            project = document.Project.Name,
            analyzedSpan = new
            {
                start = await CreatePositionAsync(document, first.GetLocation(), cancellationToken).ConfigureAwait(false),
                endLine,
                endColumn,
                statementCount
            },
            dataFlow = dataFlow is null
                ? null
                : new
                {
                    dataFlow.Succeeded,
                    variablesDeclared = DescribeFlowSymbols(dataFlow.VariablesDeclared),
                    alwaysAssigned = DescribeFlowSymbols(dataFlow.AlwaysAssigned),
                    readInside = DescribeFlowSymbols(dataFlow.ReadInside),
                    writtenInside = DescribeFlowSymbols(dataFlow.WrittenInside),
                    readOutside = DescribeFlowSymbols(dataFlow.ReadOutside),
                    writtenOutside = DescribeFlowSymbols(dataFlow.WrittenOutside),
                    dataFlowsIn = DescribeFlowSymbols(dataFlow.DataFlowsIn),
                    dataFlowsOut = DescribeFlowSymbols(dataFlow.DataFlowsOut),
                    captured = DescribeFlowSymbols(dataFlow.Captured)
                },
            controlFlow = controlFlow is null
                ? null
                : new
                {
                    controlFlow.Succeeded,
                    controlFlow.StartPointIsReachable,
                    controlFlow.EndPointIsReachable,
                    entryPoints = controlFlow.EntryPoints.Select(node => node.Kind().ToString()).ToArray(),
                    exitPoints = controlFlow.ExitPoints.Select(node => new
                    {
                        kind = node.Kind().ToString(),
                        text = Trim(node.ToString(), MaximumExcerptLength)
                    }).ToArray(),
                    returnStatements = controlFlow.ReturnStatements.Select(node => Trim(node.ToString(), MaximumExcerptLength)).ToArray()
                }
        };
        var returned = (dataFlow?.VariablesDeclared.Length ?? 0) +
                       (dataFlow?.DataFlowsIn.Length ?? 0) +
                       (dataFlow?.DataFlowsOut.Length ?? 0) +
                       (controlFlow?.ExitPoints.Length ?? 0);
        return Wrap(data, returned, false, snapshot);
    }

    private static StatementSyntax? FindRegionStatement(SyntaxToken token) =>
        token.Parent?.AncestorsAndSelf().OfType<StatementSyntax>()
            .FirstOrDefault(statement => statement.Parent is BlockSyntax or SwitchSectionSyntax);

    /// <summary>
    /// Checks supplied namespace-layering rules against exact source symbol references.
    /// </summary>
    public async Task<object> CheckArchitectureRulesAsync(
        string workspacePath,
        ArchitectureRuleInput[] rules,
        string? projectName,
        int maxResults,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rules);
        if (rules.Length is < 1 or > 50)
        {
            throw new ArgumentOutOfRangeException(nameof(rules), "Provide between 1 and 50 architecture rules.");
        }

        var snapshot = await workspaceCache.GetSnapshotAsync(workspacePath, cancellationToken).ConfigureAwait(false);
        var limit = BoundLimit(maxResults);
        var violations = new Dictionary<string, ArchitectureViolation>(StringComparer.Ordinal);
        foreach (var project in SelectProjects(snapshot.Solution, projectName))
        {
            foreach (var document in project.Documents)
            {
                var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
                var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
                if (root is null || model is null)
                {
                    continue;
                }

                var seenReferences = new HashSet<(TextSpan Span, string Target)>();
                foreach (var node in root.DescendantNodes().Where(node => node is NameSyntax or MemberAccessExpressionSyntax))
                {
                    var target = model.GetSymbolInfo(node, cancellationToken).Symbol;
                    var targetType = target switch
                    {
                        INamedTypeSymbol namedType => namedType,
                        _ => target?.ContainingType
                    };
                    var source = GetArchitectureReferenceOwner(model, node, cancellationToken);
                    if (source is null || targetType is null ||
                        !targetType.Locations.Any(location => location.IsInSource) ||
                        SymbolEqualityComparer.Default.Equals(source, targetType))
                    {
                        continue;
                    }

                    // A qualified name or member access can share its binding with its rightmost name.
                    var reference = node switch
                    {
                        QualifiedNameSyntax qualified => qualified.Right,
                        AliasQualifiedNameSyntax alias => alias.Name,
                        MemberAccessExpressionSyntax access => access.Name,
                        _ => node
                    };
                    var targetId = SymbolResolver.GetStableId(targetType);
                    if (!seenReferences.Add((reference.Span, targetId)))
                    {
                        continue;
                    }

                    var sourceNamespace = source.ContainingNamespace.ToDisplayString();
                    var targetNamespace = targetType.ContainingNamespace.ToDisplayString();
                    foreach (var rule in rules.Where(rule => NamespaceMatches(sourceNamespace, rule.FromNamespace)))
                    {
                        var forbidden = (rule.Forbid ?? []).Any(prefix => NamespaceMatches(targetNamespace, prefix));
                        var allowOnlyViolation = (rule.AllowOnly ?? []).Length > 0 &&
                                                 !(rule.AllowOnly ?? []).Any(prefix => NamespaceMatches(targetNamespace, prefix));
                        if (!forbidden && !allowOnlyViolation)
                        {
                            continue;
                        }

                        var key = $"{rule.Name}|{SymbolResolver.GetStableId(source)}|{targetId}";
                        if (!violations.TryGetValue(key, out var violation))
                        {
                            violation = new ArchitectureViolation(rule.Name, source, targetType, forbidden ? "forbidden" : "outside-allow-list", []);
                            violations[key] = violation;
                        }

                        violation.ReferenceCount++;
                        if (violation.Examples.Count < 5)
                        {
                            violation.Examples.Add(await CreatePositionAsync(document, reference.GetLocation(), cancellationToken).ConfigureAwait(false));
                        }
                    }
                }
            }
        }

        var ordered = violations.Values.OrderBy(item => item.Rule, StringComparer.Ordinal)
            .ThenBy(item => SymbolResolver.GetStableId(item.Source), StringComparer.Ordinal)
            .ToArray();
        var results = new List<object>();
        foreach (var violation in ordered.Take(limit))
        {
            results.Add(new
            {
                violation.Rule,
                violation.Reason,
                source = await DescribeSymbolAsync(violation.Source, snapshot.Solution, cancellationToken).ConfigureAwait(false),
                target = await DescribeSymbolAsync(violation.Target, snapshot.Solution, cancellationToken).ConfigureAwait(false),
                referenceCount = violation.ReferenceCount,
                examples = violation.Examples
            });
        }

        return Wrap(new { rules, violations = results }, results.Count, ordered.Length > results.Count, snapshot);
    }

    private static INamedTypeSymbol? GetArchitectureReferenceOwner(
        SemanticModel model, SyntaxNode node, CancellationToken cancellationToken)
    {
        // Type headers bind in the enclosing namespace or type, although the dependency belongs to the declared type.
        var declaration = node.Ancestors().FirstOrDefault(ancestor => ancestor is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax);
        if (declaration is not null)
        {
            return model.GetDeclaredSymbol(declaration, cancellationToken) as INamedTypeSymbol;
        }

        var enclosing = model.GetEnclosingSymbol(node.SpanStart, cancellationToken);
        return enclosing as INamedTypeSymbol ?? enclosing?.ContainingType;
    }

    /// <summary>
    /// Maps .NET stack frames to loaded source symbols and locations.
    /// </summary>
    public async Task<object> ResolveStackTraceAsync(
        string workspacePath,
        string stackTrace,
        int maxFrames,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stackTrace);
        var snapshot = await workspaceCache.GetSnapshotAsync(workspacePath, cancellationToken).ConfigureAwait(false);
        var limit = Math.Clamp(maxFrames, 1, 200);
        var parsedFrames = stackTrace.ReplaceLineEndings("\n").Split('\n')
            .Select(line => (Line: line, Match: StackFramePattern.Match(line)))
            .Where(item => item.Match.Success)
            .Take(limit + 1)
            .ToArray();
        var methods = await EnumerateSourceMethodsAsync(snapshot.Solution, cancellationToken).ConfigureAwait(false);
        var results = new List<object>();
        foreach (var frame in parsedFrames.Take(limit))
        {
            var rawSymbol = frame.Match.Groups["symbol"].Value.Trim();
            var localFunction = LocalFunctionStackPattern.Match(rawSymbol);
            var localFunctionType = localFunction.Success ? NormalizeStackSymbol(localFunction.Groups["type"].Value) : null;
            var localFunctionOwner = localFunction.Success ? localFunction.Groups["owner"].Value : null;
            var normalized = localFunction.Success
                ? $"{localFunctionType}.{localFunctionOwner}.{localFunction.Groups["method"].Value}{localFunction.Groups["signature"].Value}"
                : NormalizeStackSymbol(rawSymbol);
            var file = frame.Match.Groups["file"];
            var line = frame.Match.Groups["line"];
            int? lineNumber = null;
            if (line.Success)
            {
                if (!int.TryParse(line.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedLine) || parsedLine < 1)
                {
                    results.Add(new
                    {
                        raw = frame.Line.Trim(),
                        normalized,
                        status = "invalid",
                        candidates = Array.Empty<string>(),
                        reportedFile = file.Value,
                        reportedLineText = line.Value
                    });
                    continue;
                }

                lineNumber = parsedLine;
            }

            var openParen = normalized.IndexOf('(');
            var closeParen = normalized.LastIndexOf(')');
            var qualified = openParen >= 0 ? normalized[..openParen] : normalized;
            var genericArguments = qualified.IndexOf('[');
            if (genericArguments >= 0)
            {
                qualified = qualified[..genericArguments];
            }

            var lastDot = qualified.LastIndexOf('.');
            var methodName = localFunction.Success ? localFunction.Groups["method"].Value :
                lastDot >= 0 ? qualified[(lastDot + 1)..] : qualified;
            var typeName = localFunctionType ?? (lastDot >= 0 ? qualified[..lastDot].TrimEnd('.') : string.Empty);
            // Generated signatures can contain hidden capture parameters or describe MoveNext.
            var parameters = openParen >= 0 && closeParen > openParen && !localFunction.Success &&
                !rawSymbol.Contains("+<", StringComparison.Ordinal)
                ? SplitStackParameters(normalized[(openParen + 1)..closeParen])
                : null;
            var candidates = methods.Where(method =>
                    (method.Name.Equals(methodName, StringComparison.Ordinal) ||
                     method.MetadataName.TrimStart('.').Equals(methodName, StringComparison.Ordinal)) &&
                    (localFunctionOwner is null || IsLocalFunctionOf(method, localFunctionOwner)) &&
                    (typeName.Length == 0 || method.ContainingType.Name.Equals(typeName, StringComparison.Ordinal) ||
                     method.ContainingType.ToDisplayString(StackDeclaringTypeFormat).Equals(typeName, StringComparison.Ordinal)) &&
                    (parameters is null || parameters.Count == method.Parameters.Length &&
                     parameters.Zip(method.Parameters).All(pair => StackParameterMatches(pair.First, pair.Second))))
                .ToArray();
            var sourceMatches = file.Success && lineNumber is int sourceLine
                ? candidates.Where(method => StackFrameMatchesSource(method, file.Value, sourceLine)).ToArray()
                : [];
            var matches = sourceMatches.Length > 0 ? sourceMatches : candidates;
            var resolved = matches.Length == 1 ? matches[0] : null;
            results.Add(new
            {
                raw = frame.Line.Trim(),
                normalized,
                status = resolved is not null ? "resolved" : matches.Length > 1 ? "ambiguous" : "notFound",
                symbol = resolved is null
                    ? null
                    : await DescribeSymbolAsync(resolved, snapshot.Solution, cancellationToken).ConfigureAwait(false),
                candidates = resolved is null ? matches.Take(20).Select(SymbolResolver.GetStableId).ToArray() : [],
                reportedFile = file.Success ? file.Value : null,
                reportedLine = lineNumber
            });
        }

        return Wrap(new { frames = results }, results.Count, parsedFrames.Length > limit, snapshot);
    }

    /// <summary>
    /// Composes a strictly bounded goal-specific context package from existing semantic primitives.
    /// </summary>
    public async Task<object> GetContextBundleAsync(
        string workspacePath,
        string symbolQuery,
        string? projectName,
        string profile,
        int maxResultsPerSection,
        CancellationToken cancellationToken)
    {
        var normalizedProfile = profile.Trim().ToLowerInvariant();
        if (normalizedProfile is not ("understand" or "contract-change" or "debug-flow"))
        {
            throw new ArgumentException("profile must be understand, contract-change, or debug-flow.", nameof(profile));
        }

        var limit = Math.Clamp(maxResultsPerSection, 1, 50);
        var snapshot = await workspaceCache.GetSnapshotAsync(workspacePath, cancellationToken).ConfigureAwait(false);
        var sections = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["symbol"] = await GetSymbolInfoAsync(snapshot, symbolQuery, projectName, limit, cancellationToken).ConfigureAwait(false)
        };
        if (normalizedProfile == "understand")
        {
            var symbol = await SymbolResolver.ResolveSingleAsync(snapshot.Solution, symbolQuery, projectName, cancellationToken).ConfigureAwait(false);
            if (symbol is INamedTypeSymbol)
            {
                sections["members"] = await GetMemberSurfaceAsync(
                     snapshot, symbolQuery, projectName, null, "non-private", includeInherited: false,
                     includeExplicitInterfaceImplementations: true, memberName: null,
                     includeApplicableExtensionMethods: false, mode: "all", limit, cancellationToken).ConfigureAwait(false);
                sections["inheritance"] = await GetInheritanceGraphAsync(
                    snapshot, symbolQuery, projectName, "both", 1, includeInterfaces: true, limit, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (normalizedProfile == "contract-change")
        {
            sections["references"] = await FindReferencesAsync(snapshot, symbolQuery, projectName, null, false, limit, cancellationToken).ConfigureAwait(false);
            sections["implementations"] = await GetImplementationMapAsync(snapshot, symbolQuery, projectName, limit, cancellationToken).ConfigureAwait(false);
            var impactLimit = Math.Min(limit, 10);
            sections["impact"] = await GetAffectedSymbolsAsync(
                snapshot,
                symbolQuery,
                projectName,
                impactLimit,
                impactLimit,
                impactLimit,
                impactLimit,
                impactLimit,
                impactLimit,
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            sections["callHierarchy"] = await GetCallHierarchyAsync(
                snapshot, symbolQuery, projectName, "both", 2, limit, cancellationToken).ConfigureAwait(false);
            sections["references"] = await FindReferencesAsync(snapshot, symbolQuery, projectName, null, false, limit, cancellationToken).ConfigureAwait(false);
        }

        return Wrap(new
        {
            profile = normalizedProfile,
            maxResultsPerSection = limit,
            sections,
            recommendedNextTool = normalizedProfile switch
            {
                "contract-change" => "rename_preview or diagnostics_delta",
                "debug-flow" => "invocation_binding or region_flow",
                _ => "symbol_source"
            }
        }, sections.Count, false, snapshot);
    }

    private static void CollectPublicApi(INamespaceSymbol @namespace, string project, bool sourceOnly, ICollection<ApiSurfaceItem> results)
    {
        foreach (var type in @namespace.GetTypeMembers())
        {
            CollectPublicApi(type, project, sourceOnly, results);
        }

        foreach (var child in @namespace.GetNamespaceMembers())
        {
            CollectPublicApi(child, project, sourceOnly, results);
        }
    }

    private static void CollectPublicApi(INamedTypeSymbol type, string project, bool sourceOnly, ICollection<ApiSurfaceItem> results)
    {
        if (!IsPublicApiAccessibility(type.DeclaredAccessibility) ||
            sourceOnly && !type.Locations.Any(location => location.IsInSource))
        {
            return;
        }

        results.Add(CreateApiItem(type, project));
        foreach (var member in type.GetMembers().Where(member =>
                     member is not INamedTypeSymbol && IsPublicApiAccessibility(member.DeclaredAccessibility)))
        {
            var implicitDefaultConstructor = sourceOnly && type.TypeKind == TypeKind.Class &&
                member is IMethodSymbol { IsImplicitlyDeclared: true, MethodKind: MethodKind.Constructor, Parameters.Length: 0 };
            if (implicitDefaultConstructor ||
                !member.IsImplicitlyDeclared && (!sourceOnly || member.Locations.Any(location => location.IsInSource)))
            {
                results.Add(CreateApiItem(member, project));
            }
        }

        foreach (var nested in type.GetTypeMembers())
        {
            CollectPublicApi(nested, project, sourceOnly, results);
        }
    }

    private static ApiSurfaceItem CreateApiItem(ISymbol symbol, string project)
    {
        var baseType = symbol is INamedTypeSymbol type
            ? type.BaseType?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
            : null;
        var interfaces = symbol is INamedTypeSymbol interfaceOwner
            ? interfaceOwner.Interfaces.Select(item => item.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))
                .OrderBy(item => item, StringComparer.Ordinal).ToArray()
            : [];
        var constraints = symbol switch
        {
            INamedTypeSymbol namedType => DescribeTypeParameterConstraints(namedType.TypeParameters),
            IMethodSymbol method => DescribeTypeParameterConstraints(method.TypeParameters),
            _ => []
        };
        var contractFingerprint = string.Join("|", [baseType ?? string.Empty, .. interfaces, .. constraints]);
        return new ApiSurfaceItem(
            SymbolResolver.GetStableId(symbol),
            symbol.Kind.ToString(),
            symbol.DeclaredAccessibility.ToString(),
            SymbolResolver.GetDisplay(symbol),
            project,
            baseType,
            interfaces,
            constraints,
            contractFingerprint,
            symbol.ContainingAssembly?.Identity.Name,
            JsonSerializer.SerializeToElement(new
            {
                symbol.IsStatic,
                symbol.IsAbstract,
                symbol.IsVirtual,
                symbol.IsOverride,
                symbol.IsSealed,
                details = DescribeApiMemberContract(symbol)
            }, ApiJsonOptions),
            symbol is INamedTypeSymbol { DelegateInvokeMethod: { } invoke }
                ? JsonSerializer.SerializeToElement(new
                {
                    returnType = invoke.ReturnType.ToDisplayString(SignatureTypeArgumentFormat),
                    refKind = invoke.RefKind.ToString(),
                    parameters = invoke.Parameters.Select(parameter => new
                    {
                        parameter.Name,
                        type = parameter.Type.ToDisplayString(SignatureTypeArgumentFormat),
                        refKind = parameter.RefKind.ToString(),
                        parameter.IsOptional,
                        parameter.IsParams
                    }).ToArray()
                }, ApiJsonOptions)
                : null,
            symbol is IFieldSymbol { HasConstantValue: true } field ? DescribeApiValue(field.Type, field.ConstantValue) : null,
            DescribeApiOptionalDefaults(symbol))
        {
            AbstractMemberContainingTypeId = symbol is not INamedTypeSymbol && symbol.IsAbstract && symbol.ContainingType is { } declaringType
                ? SymbolResolver.GetStableId(declaringType)
                : null
        };
    }

    private static (string Project, string? AssemblyName, string Id) GetApiSurfaceKey(ApiSurfaceItem item) =>
        (item.Project, item.AssemblyName, item.Id);

    private static object? DescribeApiMemberContract(ISymbol symbol) => symbol switch
    {
        IMethodSymbol method => new
        {
            method.IsExtensionMethod,
            refKind = method.RefKind.ToString(),
            parameters = DescribeApiParameters(method.Parameters)
        },
        IPropertySymbol property => new
        {
            property.IsRequired,
            refKind = property.RefKind.ToString(),
            getter = property.GetMethod?.DeclaredAccessibility.ToString(),
            setter = property.SetMethod?.DeclaredAccessibility.ToString(),
            initOnly = property.SetMethod?.IsInitOnly,
            parameters = DescribeApiParameters(property.Parameters)
        },
        IFieldSymbol field => new
        {
            field.IsRequired,
            field.IsReadOnly,
            field.IsConst
        },
        INamedTypeSymbol type => new
        {
            kind = type.TypeKind.ToString(),
            type.IsReadOnly,
            type.IsRefLikeType
        },
        _ => null
    };

    private static object DescribeApiParameters(IEnumerable<IParameterSymbol> parameters) => parameters.Select(parameter => new
    {
        parameter.Name,
        refKind = parameter.RefKind.ToString(),
        parameter.IsOptional,
        parameter.IsParams
    }).ToArray();

    private static IReadOnlyList<ApiParameterDefault>? DescribeApiOptionalDefaults(ISymbol symbol)
    {
        var parameters = symbol switch
        {
            IMethodSymbol method => method.Parameters,
            IPropertySymbol property => property.Parameters,
            INamedTypeSymbol { DelegateInvokeMethod: { } invoke } => invoke.Parameters,
            _ => default
        };
        return parameters.IsDefault ? null : parameters
            .Where(parameter => parameter.IsOptional && parameter.HasExplicitDefaultValue)
            .Select(parameter => new ApiParameterDefault(parameter.Ordinal, DescribeApiValue(parameter.Type, parameter.ExplicitDefaultValue)))
            .ToArray();
    }

    private static ApiValue DescribeApiValue(ITypeSymbol type, object? value) => new(
        type.ToDisplayString(SignatureTypeArgumentFormat),
        value?.GetType().FullName,
        value switch
        {
            DateTime date => date.ToString("O", CultureInfo.InvariantCulture),
            double number => number.ToString("R", CultureInfo.InvariantCulture),
            float number => number.ToString("R", CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value?.ToString()
        });

    /// <summary>
    /// Produces deterministic generic-constraint text for baseline comparisons.
    /// </summary>
    private static string[] DescribeTypeParameterConstraints(IEnumerable<ITypeParameterSymbol> parameters)
    {
        return parameters.Select(parameter =>
            $"{parameter.Name}:{parameter.Variance}:{parameter.HasReferenceTypeConstraint}:{parameter.ReferenceTypeConstraintNullableAnnotation}:" +
            $"{parameter.HasValueTypeConstraint}:{parameter.HasUnmanagedTypeConstraint}:{parameter.HasNotNullConstraint}:" +
            $"{parameter.HasConstructorConstraint}:{string.Join(',', parameter.ConstraintTypes.Select(type => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)))}")
            .ToArray();
    }

    private static bool IsPublicApiAccessibility(Accessibility accessibility)
    {
        return accessibility is Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal;
    }

    private static async Task<IReadOnlyList<ApiSurfaceItem>> ReadApiBaselineAsync(string path, CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("The API baseline does not exist.", fullPath);
        }

        if (!Path.GetExtension(fullPath).Equals(".json", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The API baseline must be a .json or .dll file.", nameof(path));
        }

        await using var stream = File.OpenRead(fullPath);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        var element = document.RootElement.ValueKind == JsonValueKind.Array
            ? document.RootElement
            : document.RootElement.GetProperty("apis");
        return element.Deserialize<ApiSurfaceItem[]>(ApiJsonOptions) ?? [];
    }

    private static async Task<List<ApiSurfaceItem>> ReadAssemblyApiAsync(
        string assemblyPath,
        string? projectName,
        IEnumerable<MetadataReference> dependencies,
        CancellationToken cancellationToken)
    {
        var image = await File.ReadAllBytesAsync(assemblyPath, cancellationToken).ConfigureAwait(false);
        using var metadata = AssemblyMetadata.CreateFromImage(image);
        var reference = metadata.GetReference(filePath: assemblyPath);
        var compilation = CSharpCompilation.Create("CSharpMcp.ApiSurface", references: dependencies.Append(reference));
        if (compilation.GetAssemblyOrModuleSymbol(reference) is not IAssemblySymbol assembly)
        {
            throw new InvalidOperationException($"Roslyn could not read assembly metadata for '{assemblyPath}'.");
        }

        var surface = new List<ApiSurfaceItem>();
        CollectPublicApi(assembly.GlobalNamespace, projectName ?? assembly.Identity.Name, sourceOnly: false, surface);
        return surface;
    }

    private static int AccessibilityRank(string accessibility)
    {
        return accessibility switch
        {
            nameof(Accessibility.Public) => 4,
            nameof(Accessibility.ProtectedOrInternal) => 3,
            nameof(Accessibility.Protected) => 2,
            nameof(Accessibility.Internal) => 1,
            _ => 0
        };
    }

    /// <summary>
    /// Emits the selected current project and delegates DLL compatibility policy to Microsoft's ApiCompat tool.
    /// </summary>
    private static async Task<(OfficialApiCompatResult Official, IReadOnlyList<ApiSurfaceItem> Baseline, List<ApiSurfaceItem> Current)> CompareDllApiAsync(
        Project project,
        string baselinePath,
        int maxResults,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(baselinePath))
        {
            throw new FileNotFoundException("The API baseline does not exist.", baselinePath);
        }

        var compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Project '{project.Name}' did not produce a compilation.");
        var tempDirectory = Path.Combine(Path.GetTempPath(), "CSharpMCP", "ApiCompat", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        try
        {
            var currentAssembly = Path.Combine(tempDirectory, $"{compilation.AssemblyName ?? project.Name}.dll");
            await using (var stream = File.Create(currentAssembly))
            {
                var emit = compilation.Emit(stream, cancellationToken: cancellationToken);
                if (!emit.Success)
                {
                    var errors = emit.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                        .Take(20).Select(diagnostic => diagnostic.ToString());
                    throw new InvalidOperationException("The current project could not be emitted for ApiCompat: " + string.Join("; ", errors));
                }
            }

            var baseline = await ReadAssemblyApiAsync(baselinePath, projectName: null, compilation.References, cancellationToken).ConfigureAwait(false);
            var current = await ReadAssemblyApiAsync(currentAssembly, project.Name, compilation.References, cancellationToken).ConfigureAwait(false);

            var manifestRoot = FindToolManifestRoot();
            var startInfo = new ProcessStartInfo(MsBuildBootstrap.GetDotNetHostPath())
            {
                WorkingDirectory = manifestRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var argument in new[]
                     {
                         "tool", "run", "apicompat", "--", "--left", baselinePath, "--right", currentAssembly,
                         "--verbosity", "Low", "--enable-rule-attributes-must-match", "--enable-rule-cannot-change-parameter-name"
                     })
            {
                startInfo.ArgumentList.Add(argument);
            }

            var (exitCode, output, error) = await RunApiCompatProcessAsync(startInfo, cancellationToken).ConfigureAwait(false);
            var lines = string.Join(Environment.NewLine, output, error)
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var limit = BoundLimit(maxResults);
            return (new OfficialApiCompatResult(
                "Microsoft.DotNet.ApiCompat.Tool",
                exitCode,
                exitCode == 0,
                lines.Length,
                lines.Take(limit).ToArray(),
                lines.Length > limit), baseline, current);
        }
        finally
        {
            try
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Log.Warning(exception, "Could not remove the ApiCompat temporary directory {Directory}", tempDirectory);
            }
        }
    }

    internal static async Task<(int ExitCode, string Output, string Error)> RunApiCompatProcessAsync(
        ProcessStartInfo startInfo,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start the Microsoft ApiCompat tool.");
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(outputTask, errorTask).ConfigureAwait(false);
            return (process.ExitCode, await outputTask.ConfigureAwait(false), await errorTask.ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }

                using var exitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(exitTimeout.Token).ConfigureAwait(false);
            }
            catch (InvalidOperationException) when (process.HasExited)
            {
                // The process exited while cancellation was being handled.
            }
            catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or AggregateException or OperationCanceledException)
            {
                Log.Warning(exception, "Could not stop the ApiCompat process {ProcessId} after cancellation", process.Id);
            }

            throw;
        }
    }

    /// <summary>
    /// Locates the checked-in tool manifest from the deployed server or test output directory.
    /// </summary>
    private static string FindToolManifestRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, ".config", "dotnet-tools.json")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("The checked-in Microsoft ApiCompat tool manifest could not be located.");
    }

    private static object[] DescribeFlowSymbols(IEnumerable<ISymbol> symbols)
    {
        return symbols.OrderBy(SymbolResolver.GetStableId, StringComparer.Ordinal)
            .Select(symbol => (object)new
            {
                id = SymbolResolver.GetStableId(symbol),
                display = SymbolResolver.GetDisplay(symbol),
                kind = symbol.Kind.ToString()
            })
            .ToArray();
    }

    private static bool NamespaceMatches(string candidate, string prefix)
    {
        return candidate.Equals(prefix, StringComparison.Ordinal) || candidate.StartsWith($"{prefix}.", StringComparison.Ordinal);
    }

    private static string NormalizeStackSymbol(string value)
    {
        var normalized = Regex.Replace(value, @"\+<(?<method>[^>]+)>d__\d+\.MoveNext", ".${method}", RegexOptions.CultureInvariant);
        normalized = Regex.Replace(normalized, @"\+<>c(?:__DisplayClass\d+_\d+)?\.<(?<method>[^>]+)>b__[^\(]*", ".${method}", RegexOptions.CultureInvariant);
        normalized = Regex.Replace(normalized, @"`\d+", string.Empty, RegexOptions.CultureInvariant);
        return normalized.Replace('+', '.');
    }

    private static bool IsLocalFunctionOf(IMethodSymbol method, string owner)
    {
        if (method.MethodKind != MethodKind.LocalFunction)
        {
            return false;
        }

        for (var containing = method.ContainingSymbol as IMethodSymbol; containing is not null; containing = containing.ContainingSymbol as IMethodSymbol)
        {
            if (containing.MetadataName.Equals(owner, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<IReadOnlyList<IMethodSymbol>> EnumerateSourceMethodsAsync(Solution solution, CancellationToken cancellationToken)
    {
        var results = new List<IMethodSymbol>();
        foreach (var project in solution.Projects.Where(project => project.Language == LanguageNames.CSharp))
        {
            foreach (var document in project.Documents)
            {
                var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
                var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
                if (root is null || model is null)
                {
                    continue;
                }

                results.AddRange(root.DescendantNodes()
                    .Where(node => node is BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax or AccessorDeclarationSyntax or
                        PropertyDeclarationSyntax { ExpressionBody: not null } or IndexerDeclarationSyntax { ExpressionBody: not null })
                    .Select(node => model.GetDeclaredSymbol(node, cancellationToken) switch
                    {
                        IMethodSymbol method => method,
                        IPropertySymbol property => property.GetMethod,
                        _ => null
                    })
                    .OfType<IMethodSymbol>());
            }
        }

        return results;
    }

    private static IReadOnlyList<string> SplitStackParameters(string signature)
    {
        var parameters = new List<string>();
        var depth = 0;
        var start = 0;
        for (var index = 0; index < signature.Length; index++)
        {
            switch (signature[index])
            {
                case '[' or '<' or '(':
                    depth++;
                    break;
                case ']' or '>' or ')':
                    depth--;
                    break;
                case ',' when depth == 0:
                    parameters.Add(signature[start..index].Trim());
                    start = index + 1;
                    break;
            }
        }

        if (!string.IsNullOrWhiteSpace(signature[start..]))
        {
            parameters.Add(signature[start..].Trim());
        }

        return parameters;
    }

    private static bool StackParameterMatches(string reported, IParameterSymbol parameter)
    {
        var byRef = reported.StartsWith("ref ", StringComparison.Ordinal) ||
                    reported.StartsWith("out ", StringComparison.Ordinal) ||
                    reported.StartsWith("in ", StringComparison.Ordinal);
        var type = byRef ? reported[(reported.IndexOf(' ') + 1)..].TrimStart() : reported;
        if (type.EndsWith($" {parameter.Name}", StringComparison.Ordinal))
        {
            type = type[..^(parameter.Name.Length + 1)];
        }

        byRef |= type.EndsWith('&');
        if (byRef != (parameter.RefKind != RefKind.None))
        {
            return false;
        }

        type = type.TrimEnd('&').Replace(" ", string.Empty, StringComparison.Ordinal);
        return (parameter.Type.TypeKind == TypeKind.Dynamic && type is "Object" or "System.Object" or "object") ||
               MatchesDisplay(StackTypeFormat) || MatchesDisplay(ShortStackTypeFormat) ||
               MatchesDisplay(SymbolDisplayFormat.MinimallyQualifiedFormat);

        bool MatchesDisplay(SymbolDisplayFormat format)
        {
            var display = parameter.Type.ToDisplayString(format).Replace(" ", string.Empty, StringComparison.Ordinal);
            return type.Equals(display, StringComparison.Ordinal) ||
                   type.Equals(display.Replace('<', '[').Replace('>', ']'), StringComparison.Ordinal);
        }
    }

    private static bool StackFrameMatchesSource(IMethodSymbol method, string file, int line)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var normalizedFile = file.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        var zeroBasedLine = line - 1;
        return method.DeclaringSyntaxReferences.Any(reference =>
            MatchesLocation(reference.SyntaxTree.GetLineSpan(reference.Span)) ||
            MatchesLocation(reference.SyntaxTree.GetMappedLineSpan(reference.Span)));

        bool MatchesLocation(FileLinePositionSpan location)
        {
            return location.Path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
                       .Equals(normalizedFile, comparison) &&
                   zeroBasedLine >= location.StartLinePosition.Line && zeroBasedLine <= location.EndLinePosition.Line;
        }
    }

    private sealed record ApiSurfaceItem(
        string Id,
        string Kind,
        string Accessibility,
        string Signature,
        string Project,
        string? BaseType = null,
        IReadOnlyList<string>? Interfaces = null,
        IReadOnlyList<string>? TypeParameterConstraints = null,
        string? ContractFingerprint = null,
        string? AssemblyName = null,
        JsonElement? MemberContract = null,
        JsonElement? DelegateSignature = null,
        ApiValue? ConstantValue = null,
        IReadOnlyList<ApiParameterDefault>? OptionalParameterDefaults = null)
    {
        [JsonIgnore]
        public string? AbstractMemberContainingTypeId { get; init; }
    }

    private sealed record ApiValue(string Type, string? ValueType, string? Value);

    private sealed record ApiParameterDefault(int Ordinal, ApiValue DefaultValue);

    private sealed record OfficialApiCompatResult(
        string Engine,
        int ExitCode,
        bool Compatible,
        int DiagnosticCount,
        IReadOnlyList<string> Diagnostics,
        bool Truncated);

    private sealed record ArchitectureViolation(
        string Rule,
        INamedTypeSymbol Source,
        INamedTypeSymbol Target,
        string Reason,
        List<SourcePosition> Examples)
    {
        public int ReferenceCount { get; set; }
    }
}
