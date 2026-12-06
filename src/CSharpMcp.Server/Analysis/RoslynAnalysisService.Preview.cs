using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CSharpMcp.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Rename;
using Microsoft.CodeAnalysis.Text;

namespace CSharpMcp.Analysis;

/// <summary>
/// Provides non-mutating edit previews, diagnostic comparisons, and test-impact analysis.
/// </summary>
internal sealed partial class RoslynAnalysisService
{
    private const int MaximumDiagnosticBaselines = 20;
    private const int MaximumTestImpactReferencesPerSymbol = 2_000;
    private const int MaximumPreviewTextPerPage = 32_000;
    private const int MaximumSingleEditText = 16_000;
    private const int MaximumRenameBindingExamples = 50;
    private const int MaximumManualSignatureReferences = 50;
    private static readonly StringComparer PhysicalFilePathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;
    private static readonly SymbolDisplayFormat SignatureTypeArgumentFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);
    private readonly ConcurrentDictionary<string, DiagnosticBaseline> diagnosticBaselines = new(StringComparer.Ordinal);

    /// <summary>
    /// Applies a semantic rename to an immutable solution and reports the resulting text and diagnostic delta.
    /// </summary>
    public async Task<object> GetRenamePreviewAsync(
        string workspacePath,
        string symbolQuery,
        string refactorKind,
        string? newName,
        string? newSignature,
        string? projectName,
        bool renameInStrings,
        bool renameInComments,
        bool renameOverloads,
        bool renameFile,
        string? expectedFingerprint,
        string? cursor,
        int maxResults,
        CancellationToken cancellationToken)
    {
        var normalizedKind = refactorKind.Trim().ToLowerInvariant();
        if (normalizedKind is not ("rename" or "signature"))
        {
            throw new ArgumentException("refactorKind must be rename or signature.", nameof(refactorKind));
        }

        var snapshot = await workspaceCache.GetSnapshotAsync(workspacePath, cancellationToken).ConfigureAwait(false);
        var symbol = await SymbolResolver.ResolveSingleAsync(snapshot.Solution, symbolQuery, projectName, cancellationToken).ConfigureAwait(false);
        var snapshotFingerprint = await CreateSolutionFingerprintAsync(snapshot.Solution, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(expectedFingerprint) &&
            !snapshotFingerprint.Equals(expectedFingerprint, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The supplied snapshot fingerprint is stale. Re-run the preview against the current workspace before applying edits.");
        }

        if (normalizedKind == "signature")
        {
            var newParameterList = ParseSignatureParameterList(newSignature);
            var signatureFingerprint = CreatePreviewCursorFingerprint(
                snapshot, snapshotFingerprint, symbol, refactorKind: normalizedKind,
                replacement: newParameterList.ToFullString(), options: default);
            return await GetSignaturePreviewCoreAsync(
                snapshot,
                symbol,
                newSignature,
                newParameterList,
                snapshotFingerprint,
                signatureFingerprint,
                ParseCursor(cursor, "rename-preview:signature", signatureFingerprint),
                maxResults,
                cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(newName) || !SyntaxFacts.IsValidIdentifier(newName))
        {
            throw new ArgumentException("newName must be a valid C# identifier for a rename preview.", nameof(newName));
        }

        if (symbol.Name.Equals(newName, StringComparison.Ordinal))
        {
            throw new ArgumentException("The new name is identical to the current symbol name.", nameof(newName));
        }

        var renameOptions = new SymbolRenameOptions(renameOverloads, renameInStrings, renameInComments, renameFile);
        var cursorFingerprint = CreatePreviewCursorFingerprint(snapshot, snapshotFingerprint, symbol, normalizedKind, newName, renameOptions);
        var pageOffset = ParseCursor(cursor, "rename-preview:rename", cursorFingerprint);
        var relatedSymbols = await GetRenameRelatedSymbolsAsync(symbol, snapshot.Solution, cancellationToken).ConfigureAwait(false);
        var changedSolution = await Renamer.RenameSymbolAsync(
            snapshot.Solution,
            symbol,
            renameOptions,
            newName,
            cancellationToken).ConfigureAwait(false);
        var changedDocumentIds = changedSolution.GetChanges(snapshot.Solution)
            .GetProjectChanges()
            .SelectMany(change => change.GetChangedDocuments())
            .Distinct()
            .ToArray();
        var page = await CreateRefactorEditPageAsync(snapshot.Solution, changedSolution, changedDocumentIds, pageOffset,
            maxResults, cancellationToken).ConfigureAwait(false);
        var (bindingChangeCount, bindingChanges) = await FindProjectedRenameBindingChangesAsync(changedSolution, page, cancellationToken)
            .ConfigureAwait(false);
        var documentMoves = GetDocumentMoves(snapshot.Solution, changedSolution, changedDocumentIds)
            .Where(move => !page.LinkedFileConflicts.Any(conflict =>
                PhysicalFilePathComparer.Equals(conflict.File, Path.GetFullPath(move.OldFile))))
            .ToArray();
        var affectedProjectIds = GetPreviewAffectedProjects(snapshot.Solution, changedDocumentIds.Concat(page.ProjectedDocuments.Keys));

        var originalDiagnostics = await CollectDiagnosticRecordsAsync(
            snapshot.Solution,
            affectedProjectIds,
            DiagnosticSeverity.Warning,
            includeAnalyzers: false,
            cancellationToken).ConfigureAwait(false);
        var renamedDiagnostics = await CollectDiagnosticRecordsAsync(
            page.ValidationSolution,
            affectedProjectIds,
            DiagnosticSeverity.Warning,
            includeAnalyzers: false,
            cancellationToken).ConfigureAwait(false);
        var introduced = CompareDiagnosticRecords(originalDiagnostics, renamedDiagnostics).Introduced.Take(200).ToArray();
        var containingConflict = symbol.ContainingType?.GetMembers(newName)
            .Where(member => !relatedSymbols.Any(related => SymbolEqualityComparer.Default.Equals(related, member)))
            .Select(SymbolResolver.GetStableId)
            .Distinct(StringComparer.Ordinal)
            .ToArray() ?? [];
        var roslynConflictAnnotations = new List<object>();
        foreach (var documentId in changedDocumentIds)
        {
            var changedDocument = changedSolution.GetDocument(documentId);
            var changedRoot = changedDocument is null
                ? null
                : await changedDocument.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            if (changedDocument is null || changedRoot is null)
            {
                continue;
            }

            foreach (var annotated in changedRoot.GetAnnotatedNodesAndTokens(ConflictAnnotation.Kind).Take(50 - roslynConflictAnnotations.Count))
            {
                var conflictLocation = annotated.GetLocation();
                if (conflictLocation is null)
                {
                    continue;
                }

                roslynConflictAnnotations.Add(new
                {
                    location = await CreatePositionAsync(changedDocument, conflictLocation, cancellationToken).ConfigureAwait(false),
                    descriptions = annotated.GetAnnotations(ConflictAnnotation.Kind)
                        .Select(annotation => annotation.Data)
                        .Where(data => !string.IsNullOrWhiteSpace(data))
                        .ToArray()
                });
            }

            if (roslynConflictAnnotations.Count >= 50)
            {
                break;
            }
        }

        var relatedDescriptors = new List<SymbolDescriptor>(relatedSymbols.Count);
        foreach (var related in relatedSymbols)
        {
            relatedDescriptors.Add(await DescribeSymbolAsync(related, snapshot.Solution, cancellationToken).ConfigureAwait(false));
        }

        var data = new
        {
            symbol = await DescribeSymbolAsync(symbol, snapshot.Solution, cancellationToken).ConfigureAwait(false),
            refactorKind = normalizedKind,
            newName,
            options = new { renameInStrings, renameInComments, renameOverloads, renameFile },
            relatedSymbols = relatedDescriptors,
            changedDocuments = page.Documents.Count,
            totalChanges = page.TotalChanges,
            pageOffset,
            nextCursor = page.HasMore
                ? CreateCursor("rename-preview:rename", cursorFingerprint, page.NextOffset)
                : null,
            changes = page.Changes,
            documents = page.Documents,
            documentMoves,
            omittedOversizedEdits = page.OmittedOversizedEdits,
            freshness = new
            {
                snapshotLoadedAt = snapshot.LoadedAt,
                snapshotFingerprint,
                expectedFingerprintAccepted = expectedFingerprint,
                requirement = "Re-run rename_preview if repository files change before applying this preview."
            },
            conflicts = new
            {
                existingMembersWithNewName = containingConflict,
                roslynConflictAnnotations,
                introducedDiagnostics = introduced,
                page.LinkedFileConflicts,
                bindingChangeCount,
                bindingChanges,
                hasPotentialConflict = containingConflict.Length > 0 || roslynConflictAnnotations.Count > 0 ||
                    page.LinkedFileConflicts.Count > 0 || bindingChangeCount > 0 ||
                    introduced.Any(record => record.Severity == DiagnosticSeverity.Error.ToString())
            },
            appliedToDisk = false
        };
        return Wrap(data, page.Changes.Count, page.Truncated, snapshot);
    }

    private static async Task<(int Count, IReadOnlyList<object> Examples)> FindProjectedRenameBindingChangesAsync(
        Solution renamedSolution, RefactorEditPage page, CancellationToken cancellationToken)
    {
        if (page.ProjectedDocuments.Count == 0)
        {
            return (0, []);
        }

        // Roslyn validates its own rename. Compare that plan with the physical patch, which can add edits
        // to independent linked contexts and can alter bindings in their dependents.
        var affectedProjects = GetPreviewAffectedProjects(renamedSolution, page.ProjectedDocuments.Keys);
        var count = 0;
        var examples = new List<object>();
        foreach (var planned in renamedSolution.Projects.Where(project => affectedProjects.Contains(project.Id))
                     .SelectMany(project => project.Documents))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var projected = page.ValidationSolution.GetDocument(planned.Id)!;
            var plannedRoot = await planned.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            var projectedRoot = await projected.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            var plannedModel = await planned.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
            var projectedModel = await projected.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
            if (plannedRoot is null || projectedRoot is null || plannedModel is null || projectedModel is null)
            {
                continue;
            }

            var changes = page.ProjectedDocuments.ContainsKey(planned.Id)
                ? (await projected.GetTextChangesAsync(planned, cancellationToken).ConfigureAwait(false)).OrderBy(change => change.Span.Start).ToArray()
                : [];
            foreach (var name in plannedRoot.DescendantNodes(descendIntoTrivia: true).OfType<SimpleNameSyntax>())
            {
                if (plannedModel.GetSymbolInfo(name, cancellationToken).Symbol is not { } expected)
                {
                    continue;
                }

                var end = MapRenameIdentifierEnd(name.Identifier.Span.End, changes);
                var token = end > projectedRoot.FullSpan.Start && end <= projectedRoot.FullSpan.End
                    ? projectedRoot.FindToken(end - 1, findInsideTrivia: true)
                    : default;
                var actual = token.Span.End == end && token.Parent is SimpleNameSyntax projectedName && token == projectedName.Identifier
                    ? projectedModel.GetSymbolInfo(projectedName, cancellationToken).Symbol
                    : null;
                if (actual is not null && (SymbolEqualityComparer.Default.Equals(expected, actual) ||
                    Equals(expected.ContainingAssembly?.Identity, actual.ContainingAssembly?.Identity) &&
                    SymbolResolver.GetStableId(expected) == SymbolResolver.GetStableId(actual)))
                {
                    continue;
                }

                count++;
                if (examples.Count < MaximumRenameBindingExamples)
                {
                    examples.Add(new
                    {
                        location = await CreatePositionAsync(planned, name.Identifier.GetLocation(), cancellationToken).ConfigureAwait(false),
                        status = actual is null ? "unresolved" : "rebound",
                        originalTarget = SymbolResolver.GetStableId(expected),
                        actualTarget = actual is null ? null : SymbolResolver.GetStableId(actual)
                    });
                }
            }
        }

        return (count, examples);
    }

    private static int MapRenameIdentifierEnd(int originalEnd, IReadOnlyList<TextChange> changes)
    {
        // Track the end of the identifier so adding a qualifier before it preserves the lookup.
        var projectedEnd = originalEnd;
        foreach (var change in changes)
        {
            if (change.Span.Start >= originalEnd)
            {
                break;
            }

            projectedEnd += (change.NewText?.Length ?? 0) - (Math.Min(change.Span.End, originalEnd) - change.Span.Start);
            if (change.Span.End >= originalEnd)
            {
                break;
            }
        }

        return projectedEnd;
    }

    private static string CreatePreviewCursorFingerprint(
        WorkspaceSnapshot snapshot,
        string snapshotFingerprint,
        ISymbol symbol,
        string refactorKind,
        string replacement,
        SymbolRenameOptions options)
    {
        var declarations = symbol.DeclaringSyntaxReferences.Select(reference => new
        {
            projectId = snapshot.Solution.GetDocument(reference.SyntaxTree)?.Project.Id.Id,
            reference.SyntaxTree.FilePath,
            reference.Span
        });
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            snapshotFingerprint,
            snapshot.LoadedAt,
            symbol = SymbolResolver.GetStableId(symbol),
            declarations,
            refactorKind,
            replacement,
            options.RenameOverloads,
            options.RenameInStrings,
            options.RenameInComments,
            options.RenameFile
        });
        return Convert.ToHexString(SHA256.HashData(payload));
    }

    /// <summary>
    /// Produces a stable identifier for the immutable solution version used by a preview.
    /// </summary>
    private static async Task<string> CreateSolutionFingerprintAsync(Solution solution, CancellationToken cancellationToken)
    {
        var documents = solution.Projects
            .OrderBy(project => project.FilePath, StringComparer.OrdinalIgnoreCase)
            .SelectMany(project => project.Documents.OrderBy(document => document.FilePath, StringComparer.OrdinalIgnoreCase))
            .ToArray();
        var identities = new List<string>(documents.Length);
        foreach (var document in documents)
        {
            var version = await document.GetTextVersionAsync(cancellationToken).ConfigureAwait(false);
            identities.Add($"{document.FilePath}:{version}");
        }

        var input = string.Join('|', identities);
        return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(input)));
    }

    /// <summary>
    /// Produces a compiler-bound signature preview for a method and its related declarations and call sites.
    /// </summary>
    private async Task<object> GetSignaturePreviewCoreAsync(
        WorkspaceSnapshot snapshot,
        ISymbol symbol,
        string? newSignature,
        ParameterListSyntax newParameterList,
        string snapshotFingerprint,
        string cursorFingerprint,
        int pageOffset,
        int maxResults,
        CancellationToken cancellationToken)
    {
        if (symbol is not IMethodSymbol method)
        {
            throw new ArgumentException("A signature preview requires a method or constructor symbol.", nameof(symbol));
        }

        var relatedSymbols = await GetRenameRelatedSymbolsAsync(method, snapshot.Solution, cancellationToken).ConfigureAwait(false);
        var relatedMethods = relatedSymbols.OfType<IMethodSymbol>()
            .Append(method)
            .Distinct<IMethodSymbol>(SymbolEqualityComparer.Default)
            .ToArray();
        var changesByDocument = new Dictionary<DocumentId, Dictionary<TextSpan, SignatureEdit>>();
        var unsupportedDeclarations = new List<(Document Document, Location Location)>();

        for (var methodIndex = 0; methodIndex < relatedMethods.Length; methodIndex++)
        {
            foreach (var syntaxReference in relatedMethods[methodIndex].DeclaringSyntaxReferences)
            {
                var declaration = await syntaxReference.GetSyntaxAsync(cancellationToken).ConfigureAwait(false);
                var parameterList = declaration switch
                {
                    BaseMethodDeclarationSyntax baseMethod => baseMethod.ParameterList,
                    LocalFunctionStatementSyntax localFunction => localFunction.ParameterList,
                    TypeDeclarationSyntax type when relatedMethods[methodIndex].MethodKind == MethodKind.Constructor => type.ParameterList,
                    _ => null
                };
                var document = snapshot.Solution.GetDocument(syntaxReference.SyntaxTree);
                if (parameterList is null || document is null || SyntaxFactory.AreEquivalent(parameterList, newParameterList))
                {
                    continue;
                }

                if (declaration is RecordDeclarationSyntax)
                {
                    unsupportedDeclarations.Add((document, parameterList.GetLocation()));
                    continue;
                }

                AddSignatureChange(changesByDocument, document.Id, parameterList.Span, new SignatureEdit(methodIndex));
            }
        }

        if (unsupportedDeclarations.Count > 0)
        {
            changesByDocument.Clear();
        }

        var manualReferences = new HashSet<(DocumentId Document, TextSpan Span)>();
        var removedArguments = new HashSet<(DocumentId Document, TextSpan Span)>();
        var duplicateEditsRemoved = 0;
        var trackedMethods = relatedMethods.Concat(relatedMethods
                .SelectMany(GetSignatureLookupCandidates)
                .Where(overload => !relatedMethods.Any(related => SignatureMethodsMatch(overload, related))))
            .Distinct<IMethodSymbol>(SymbolEqualityComparer.Default)
            .ToArray();
        foreach (var trackedMethod in changesByDocument.Count == 0 ? [] : trackedMethods)
        {
            var rewritesReferences = relatedMethods.Any(related => SignatureMethodsMatch(trackedMethod, related));
            var referenceGroups = await SymbolFinder.FindReferencesAsync(
                trackedMethod,
                snapshot.Solution,
                cancellationToken).ConfigureAwait(false);
            foreach (var reference in referenceGroups
                         .Where(group => group.Definition is IMethodSymbol definition &&
                                          SignatureMethodsMatch(definition, trackedMethod))
                         .SelectMany(group => group.Locations))
            {
                var root = await reference.Document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
                var model = await reference.Document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
                var node = root?.FindNode(reference.Location.SourceSpan, getInnermostNodeForTie: true);
                var span = reference.Location.SourceSpan;
                if (node is null || model is null ||
                    FindSignatureCallSite(node, span, model, trackedMethods, relatedMethods.Length, newParameterList,
                        cancellationToken) is not { } callSite)
                {
                    if (rewritesReferences && node?.AncestorsAndSelf().OfType<InvocationExpressionSyntax>().Any(invocation =>
                            model?.GetOperation(invocation, cancellationToken) is INameOfOperation) != true)
                    {
                        manualReferences.Add((reference.Document.Id, span));
                    }

                    continue;
                }

                foreach (var removedArgument in callSite.RemovedArgumentsRequiringReview)
                {
                    removedArguments.Add((reference.Document.Id, removedArgument));
                }

                if (!AddSignatureChange(changesByDocument, reference.Document.Id, callSite.Span,
                        new SignatureEdit(callSite.MethodIndex, callSite)))
                {
                    if (callSite.Rewrite)
                    {
                        duplicateEditsRemoved++;
                    }
                }
            }
        }

        if (changesByDocument.Count > 0)
        {
            await TrackSignatureExtensionCallsAsync(snapshot.Solution, relatedMethods, changesByDocument, cancellationToken)
                .ConfigureAwait(false);
        }

        var changedSolution = snapshot.Solution;
        foreach (var (documentId, replacements) in changesByDocument)
        {
            var document = snapshot.Solution.GetDocument(documentId)
                ?? throw new InvalidOperationException("A signature change no longer maps to a source document.");
            var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("A signature change no longer has a syntax root.");
            var nodes = replacements.Keys.Select(span => root.FindNode(span, getInnermostNodeForTie: true));
            var changedRoot = root.ReplaceNodes(nodes, (original, rewritten) =>
            {
                var edit = replacements[original.Span];
                var replacement = edit.CallSite switch
                {
                    { Rewrite: true } callSite => RewriteSignatureArguments((ArgumentListSyntax)rewritten, callSite, newParameterList),
                    null => newParameterList.WithTriviaFrom(rewritten),
                    _ => rewritten
                };
                return replacement.WithAdditionalAnnotations(edit.Annotation);
            });
            changedSolution = changedSolution.WithDocumentSyntaxRoot(documentId, changedRoot);
        }

        var editedDocuments = changesByDocument.Where(entry => entry.Value.Values.Any(edit => edit.CallSite?.Rewrite != false))
            .Select(entry => entry.Key).ToArray();
        var page = await CreateRefactorEditPageAsync(snapshot.Solution, changedSolution, editedDocuments, pageOffset,
            maxResults, cancellationToken).ConfigureAwait(false);
        var bindingChanges = await FindSignatureBindingChangesAsync(snapshot.Solution, page, changesByDocument,
            cancellationToken).ConfigureAwait(false);
        var affectedProjectIds = GetPreviewAffectedProjects(snapshot.Solution, editedDocuments.Concat(page.ProjectedDocuments.Keys));
        var originalDiagnostics = await CollectDiagnosticRecordsAsync(
            snapshot.Solution,
            affectedProjectIds,
            DiagnosticSeverity.Warning,
            includeAnalyzers: false,
            cancellationToken).ConfigureAwait(false);
        var changedDiagnostics = await CollectDiagnosticRecordsAsync(
            page.ValidationSolution,
            affectedProjectIds,
            DiagnosticSeverity.Warning,
            includeAnalyzers: false,
            cancellationToken).ConfigureAwait(false);
        var introduced = CompareDiagnosticRecords(originalDiagnostics, changedDiagnostics).Introduced.Take(200).ToArray();
        var relatedDescriptors = new List<SymbolDescriptor>();
        foreach (var related in relatedMethods)
        {
            relatedDescriptors.Add(await DescribeSymbolAsync(related, snapshot.Solution, cancellationToken).ConfigureAwait(false));
        }

        var manualReviewLocations = new List<SourcePosition>();
        var unsupportedDeclarationReviews = new List<object>();
        foreach (var (document, location) in unsupportedDeclarations.Take(MaximumManualSignatureReferences))
        {
            var position = await CreatePositionAsync(document, location, cancellationToken).ConfigureAwait(false);
            manualReviewLocations.Add(position);
            unsupportedDeclarationReviews.Add(new
            {
                location = position,
                reason = "Changing a positional record constructor requires reviewing the synthesized properties and deconstruction contract."
            });
        }

        var bindingReviewLocations = new List<object>();
        foreach (var change in bindingChanges.Take(MaximumManualSignatureReferences - manualReviewLocations.Count))
        {
            var document = snapshot.Solution.GetDocument(change.DocumentId)!;
            var tree = await document.GetSyntaxTreeAsync(cancellationToken).ConfigureAwait(false);
            var location = await CreatePositionAsync(document, Location.Create(tree!, change.Span), cancellationToken)
                .ConfigureAwait(false);
            manualReviewLocations.Add(location);
            bindingReviewLocations.Add(new
            {
                location,
                originalTarget = SymbolResolver.GetStableId((change.OriginalTarget.ReducedFrom ?? change.OriginalTarget).OriginalDefinition),
                actualTarget = change.ActualTarget is { } actual ? SymbolResolver.GetStableId(actual.OriginalDefinition) : null,
                originalTypeArguments = FormatSignatureTypeArguments(change.OriginalTarget),
                actualTypeArguments = change.ActualTarget is { } target ? FormatSignatureTypeArguments(target) : [],
                status = change.Status,
                candidateReason = change.CandidateReason.ToString()
            });
        }

        foreach (var (documentId, span) in removedArguments.Concat(manualReferences)
                     .Take(MaximumManualSignatureReferences - manualReviewLocations.Count))
        {
            var document = snapshot.Solution.GetDocument(documentId)!;
            var tree = await document.GetSyntaxTreeAsync(cancellationToken).ConfigureAwait(false);
            if (tree is not null)
            {
                manualReviewLocations.Add(await CreatePositionAsync(document, Location.Create(tree, span), cancellationToken)
                    .ConfigureAwait(false));
            }
        }

        return Wrap(new
        {
            refactorKind = "signature",
            symbol = await DescribeSymbolAsync(method, snapshot.Solution, cancellationToken).ConfigureAwait(false),
            requestedSignature = newSignature,
            normalizedParameterList = newParameterList.ToString(),
            relatedSymbols = relatedDescriptors,
            changedDocuments = page.Documents.Count,
            totalChanges = page.TotalChanges,
            pageOffset,
            nextCursor = page.HasMore
                ? CreateCursor("rename-preview:signature", cursorFingerprint, page.NextOffset)
                : null,
            changes = page.Changes,
            documents = page.Documents,
            omittedOversizedEdits = page.OmittedOversizedEdits,
            freshness = new
            {
                snapshotLoadedAt = snapshot.LoadedAt,
                snapshotFingerprint,
                requirement = "Pass this fingerprint as expectedFingerprint before relying on a subsequent preview."
            },
            conflicts = new
            {
                introducedDiagnostics = introduced,
                manualReviewLocations,
                unsupportedDeclarations = unsupportedDeclarationReviews,
                page.LinkedFileConflicts,
                manualReviewCount = removedArguments.Count + manualReferences.Count + bindingChanges.Count + unsupportedDeclarations.Count,
                removedArgumentReviewCount = removedArguments.Count,
                bindingChangeCount = bindingChanges.Count,
                bindingChanges = bindingReviewLocations,
                hasPotentialConflict = removedArguments.Count > 0 || manualReferences.Count > 0 || bindingChanges.Count > 0 ||
                    unsupportedDeclarations.Count > 0 || page.LinkedFileConflicts.Count > 0 ||
                    introduced.Any(record => record.Severity == DiagnosticSeverity.Error.ToString())
            },
            duplicateEditsRemoved,
            limitation = "Added required parameters receive compiler-valid default(Type) arguments. Review those placeholders for intended runtime values before applying the patch.",
            appliedToDisk = false
        }, page.Changes.Count, page.Truncated, snapshot);
    }

    private static HashSet<ProjectId> GetPreviewAffectedProjects(Solution solution, IEnumerable<DocumentId> changedDocuments)
    {
        var projects = changedDocuments.Select(id => id.ProjectId).Distinct().ToArray();
        var dependencyGraph = solution.GetProjectDependencyGraph();
        return projects.Concat(projects.SelectMany(dependencyGraph.GetProjectsThatTransitivelyDependOnThisProject)).ToHashSet();
    }

    private static async Task TrackSignatureExtensionCallsAsync(
        Solution solution,
        IReadOnlyList<IMethodSymbol> relatedMethods,
        Dictionary<DocumentId, Dictionary<TextSpan, SignatureEdit>> changesByDocument,
        CancellationToken cancellationToken)
    {
        var names = relatedMethods.Where(method => method.MethodKind == MethodKind.Ordinary)
            .Select(method => method.Name).ToHashSet(StringComparer.Ordinal);
        if (names.Count == 0)
        {
            return;
        }

        var projects = GetPreviewAffectedProjects(solution, changesByDocument.Keys);
        foreach (var project in solution.Projects.Where(project => projects.Contains(project.Id) && project.Language == LanguageNames.CSharp))
        {
            foreach (var document in project.Documents)
            {
                var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
                if (root is null)
                {
                    continue;
                }

                SemanticModel? model = null;
                foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var name = invocation.Expression switch
                    {
                        MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
                        MemberBindingExpressionSyntax access => access.Name.Identifier.ValueText,
                        _ => string.Empty
                    };
                    if (!names.Contains(name))
                    {
                        continue;
                    }

                    model ??= await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
                    if (model?.GetSymbolInfo(invocation, cancellationToken).Symbol is IMethodSymbol { ReducedFrom: not null } &&
                        GetSignatureOperation(model, invocation, cancellationToken).Method is { } extension)
                    {
                        // Existing edits take precedence. An extension outside the edited declarations must keep its original target.
                        var span = invocation.ArgumentList.Span;
                        var callSite = new SignatureCallSite(span, -1, extension, false, true, [], []);
                        AddSignatureChange(changesByDocument, document.Id, span, new SignatureEdit(callSite.MethodIndex, callSite));
                    }
                }
            }
        }
    }

    /// <summary>
    /// Parses a caller-supplied parameter list without accepting a method body or unrelated syntax.
    /// </summary>
    private static ParameterListSyntax ParseSignatureParameterList(string? newSignature)
    {
        if (string.IsNullOrWhiteSpace(newSignature))
        {
            throw new ArgumentException("newSignature is required for a signature preview.", nameof(newSignature));
        }

        var text = newSignature.Trim();
        var openParenthesis = text.IndexOf('(');
        if (openParenthesis < 0)
        {
            throw new ArgumentException("newSignature must contain a C# parameter list.", nameof(newSignature));
        }

        var parameterText = text[openParenthesis..];
        var parsed = SyntaxFactory.ParseMemberDeclaration($"void __SignaturePreview{parameterText} {{ }}") as MethodDeclarationSyntax;
        if (parsed is null || parsed.ContainsDiagnostics || !parameterText.EndsWith(')'))
        {
            throw new ArgumentException("newSignature must be a valid C# parameter list such as '(int id, string name)'.", nameof(newSignature));
        }

        return parsed.ParameterList.WithoutTrivia();
    }

    private static SignatureCallSite? FindSignatureCallSite(
        SyntaxNode node,
        TextSpan referenceSpan,
        SemanticModel model,
        IMethodSymbol[] trackedMethods,
        int editedMethodCount,
        ParameterListSyntax newParameterList,
        CancellationToken cancellationToken)
    {
        var call = node.AncestorsAndSelf().FirstOrDefault(candidate =>
            candidate is InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax or ConstructorInitializerSyntax);
        var (argumentList, targetSpan) = call switch
        {
            InvocationExpressionSyntax invocation => (invocation.ArgumentList, invocation.Expression.Span),
            ObjectCreationExpressionSyntax creation => (creation.ArgumentList, creation.Type.Span),
            ImplicitObjectCreationExpressionSyntax creation => (creation.ArgumentList, creation.NewKeyword.Span),
            ConstructorInitializerSyntax initializer => (initializer.ArgumentList, initializer.ThisOrBaseKeyword.Span),
            _ => (null, default(TextSpan))
        };

        if (call is null || argumentList is null || !targetSpan.Contains(referenceSpan))
        {
            return null;
        }

        var (calledMethod, boundArguments) = GetSignatureOperation(model, call, cancellationToken);
        if (calledMethod is null)
        {
            return null;
        }

        var methodIndex = Array.FindIndex(trackedMethods, tracked => SignatureMethodsMatch(calledMethod, tracked));
        if (methodIndex < 0)
        {
            return null;
        }

        if (methodIndex >= editedMethodCount)
        {
            // Existing calls to other applicable declarations can also change target.
            return new SignatureCallSite(argumentList.Span, methodIndex, calledMethod, false, false, [], []);
        }

        var isReducedExtension = model.GetSymbolInfo(call, cancellationToken).Symbol is IMethodSymbol { ReducedFrom: not null };
        var retainedParameters = GetSignatureParameters(newParameterList, isReducedExtension)
            .Select(parameter => parameter.Identifier.ValueText)
            .ToHashSet(StringComparer.Ordinal);
        var explicitArguments = boundArguments
            .Where(argument => argument.ArgumentKind == ArgumentKind.Explicit && argument.Syntax is ArgumentSyntax)
            .ToDictionary(argument => argument.Syntax.Span);
        var expandedParameter = boundArguments.FirstOrDefault(argument =>
            argument.ArgumentKind is ArgumentKind.ParamArray or ArgumentKind.ParamCollection)?.Parameter;
        var bindings = new List<SignatureArgumentBinding>(argumentList.Arguments.Count);
        var removedArguments = new List<TextSpan>();
        foreach (var argument in argumentList.Arguments)
        {
            SignatureArgumentBinding binding;
            IOperation? value;
            if (explicitArguments.TryGetValue(argument.Span, out var boundArgument) && boundArgument.Parameter is { } parameter)
            {
                binding = new SignatureArgumentBinding(parameter, IsExpanded: false);
                value = boundArgument.Value;
            }
            else if (expandedParameter is not null && argument.NameColon is null)
            {
                binding = new SignatureArgumentBinding(expandedParameter, IsExpanded: true);
                value = model.GetOperation(argument.Expression, cancellationToken);
            }
            else
            {
                return null;
            }

            bindings.Add(binding);
            // Only compile-time constants with no custom conversion can be dropped without review.
            if (!retainedParameters.Contains(binding.Parameter.Name) &&
                (argument.RefKindKeyword.RawKind != 0 || value?.ConstantValue.HasValue != true ||
                 model.GetConversion(argument.Expression, cancellationToken).IsUserDefined))
            {
                removedArguments.Add(argument.Span);
            }
        }

        return new SignatureCallSite(argumentList.Span, methodIndex, calledMethod, true, isReducedExtension, bindings, removedArguments);
    }

    private static IEnumerable<ParameterSyntax> GetSignatureParameters(ParameterListSyntax parameters, bool isReducedExtension) =>
        parameters.Parameters.Where(parameter => !isReducedExtension || !parameter.Modifiers.Any(SyntaxKind.ThisKeyword));

    private static IEnumerable<IMethodSymbol> GetSignatureLookupCandidates(IMethodSymbol method)
    {
        if (method.MethodKind == MethodKind.LocalFunction)
        {
            yield break;
        }

        var containingType = method.ContainingType;
        var lookupTypes = new List<INamedTypeSymbol> { containingType };
        if (method.MethodKind == MethodKind.Ordinary)
        {
            for (var baseType = containingType.BaseType; baseType is not null; baseType = baseType.BaseType)
            {
                lookupTypes.Add(baseType);
            }

            if (containingType.TypeKind == TypeKind.Interface)
            {
                lookupTypes.AddRange(containingType.AllInterfaces);
            }
        }

        foreach (var type in lookupTypes)
        {
            foreach (var candidate in type.GetMembers(method.Name).OfType<IMethodSymbol>())
            {
                yield return candidate.OriginalDefinition;
            }
        }
    }

    private static (IMethodSymbol? Method, ImmutableArray<IArgumentOperation> Arguments) GetSignatureOperation(
        SemanticModel model, SyntaxNode call, CancellationToken cancellationToken) =>
        model.GetOperation(call, cancellationToken) switch
        {
            IInvocationOperation invocation => (invocation.TargetMethod, invocation.Arguments),
            IObjectCreationOperation creation => (creation.Constructor, creation.Arguments),
            _ => (null, [])
        };

    private static string[] FormatSignatureTypeArguments(IMethodSymbol method) =>
        method.TypeArguments.Select(type => type.ToDisplayString(SignatureTypeArgumentFormat)).ToArray();

    private static bool SignatureTypeArgumentsMatch(IMethodSymbol before, IMethodSymbol after)
    {
        return before.TypeArguments.Length == after.TypeArguments.Length &&
            before.TypeArguments.Zip(after.TypeArguments).All(pair =>
                SymbolEqualityComparer.IncludeNullability.Equals(pair.First, pair.Second) ||
                Equals(pair.First.ContainingAssembly?.Identity, pair.Second.ContainingAssembly?.Identity) &&
                pair.First.ToDisplayString(SignatureTypeArgumentFormat) == pair.Second.ToDisplayString(SignatureTypeArgumentFormat));
    }

    private static bool SignatureMethodsMatch(IMethodSymbol candidate, IMethodSymbol related)
    {
        var definition = (candidate.ReducedFrom ?? candidate).OriginalDefinition;
        var relatedDefinition = (related.ReducedFrom ?? related).OriginalDefinition;
        return SymbolEqualityComparer.Default.Equals(definition, relatedDefinition) ||
               (Equals(definition.ContainingAssembly?.Identity, relatedDefinition.ContainingAssembly?.Identity) &&
                definition.GetDocumentationCommentId() is { } id && id == relatedDefinition.GetDocumentationCommentId());
    }

    private static ArgumentListSyntax RewriteSignatureArguments(
        ArgumentListSyntax argumentList,
        SignatureCallSite callSite,
        ParameterListSyntax newParameterList)
    {
        var parameters = GetSignatureParameters(newParameterList, callSite.IsReducedExtension)
            .ToDictionary(parameter => parameter.Identifier.ValueText, StringComparer.Ordinal);
        var supplied = new HashSet<string>(StringComparer.Ordinal);
        var arguments = argumentList.Arguments;
        var rewritten = new List<(ArgumentSyntax Argument, int LastOriginalIndex)>();
        for (var index = 0; index < arguments.Count; index++)
        {
            var binding = callSite.Bindings[index];
            if (!parameters.TryGetValue(binding.Parameter.Name, out var parameter))
            {
                continue;
            }

            var argument = arguments[index];
            if (binding.IsExpanded)
            {
                var start = index;
                while (index + 1 < arguments.Count && callSite.Bindings[index + 1] == binding)
                {
                    index++;
                }

                argument = PackExpandedArguments(arguments, start, index, binding.Parameter.Type);
            }

            supplied.Add(binding.Parameter.Name);
            rewritten.Add((WithArgumentName(argument, parameter), index));
        }

        foreach (var (name, parameter) in parameters)
        {
            if (supplied.Contains(name) || parameter.Default is not null || parameter.Modifiers.Any(SyntaxKind.ParamsKeyword))
            {
                continue;
            }

            var type = parameter.Type ?? SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.ObjectKeyword));
            var placeholder = SyntaxFactory.Argument(SyntaxFactory.DefaultExpression(type.WithoutTrivia()));
            rewritten.Add((WithArgumentName(placeholder, parameter), -1));
        }

        var separators = rewritten.SkipLast(1).Select(slot =>
            slot.LastOriginalIndex >= 0 && slot.LastOriginalIndex < arguments.SeparatorCount
                ? arguments.GetSeparator(slot.LastOriginalIndex)
                : SyntaxFactory.Token(SyntaxKind.CommaToken).WithTrailingTrivia(SyntaxFactory.Space));
        return argumentList.WithArguments(SyntaxFactory.SeparatedList(rewritten.Select(slot => slot.Argument), separators));
    }

    private static ArgumentSyntax WithArgumentName(ArgumentSyntax argument, ParameterSyntax parameter)
    {
        if (argument.NameColon?.Name.Identifier.ValueText == parameter.Identifier.ValueText)
        {
            return argument;
        }

        var name = SyntaxFactory.NameColon(SyntaxFactory.IdentifierName(parameter.Identifier.WithoutTrivia()));
        return argument.WithNameColon(name.WithTrailingTrivia(SyntaxFactory.Space));
    }

    private static ArgumentSyntax PackExpandedArguments(
        SeparatedSyntaxList<ArgumentSyntax> arguments,
        int start,
        int end,
        ITypeSymbol type)
    {
        var expressions = Enumerable.Range(start, end - start + 1).Select(index => arguments[index].Expression);
        var separators = Enumerable.Range(start, end - start).Select(arguments.GetSeparator);
        if (type is IArrayTypeSymbol)
        {
            var arrayType = (ArrayTypeSyntax)SyntaxFactory.ParseTypeName(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
            var initializer = SyntaxFactory.InitializerExpression(
                SyntaxKind.ArrayInitializerExpression, SyntaxFactory.SeparatedList(expressions, separators));
            var array = SyntaxFactory.ArrayCreationExpression(arrayType, initializer)
                .WithNewKeyword(SyntaxFactory.Token(SyntaxKind.NewKeyword).WithTrailingTrivia(SyntaxFactory.Space));
            return SyntaxFactory.Argument(array);
        }

        var elements = expressions.Select(expression => (CollectionElementSyntax)SyntaxFactory.ExpressionElement(expression));
        return SyntaxFactory.Argument(SyntaxFactory.CollectionExpression(SyntaxFactory.SeparatedList(elements, separators)));
    }

    private static bool AddSignatureChange(
        IDictionary<DocumentId, Dictionary<TextSpan, SignatureEdit>> changesByDocument,
        DocumentId documentId,
        TextSpan span,
        SignatureEdit edit)
    {
        if (!changesByDocument.TryGetValue(documentId, out var changes))
        {
            changes = [];
            changesByDocument[documentId] = changes;
        }

        return changes.TryAdd(span, edit);
    }

    private static async Task<IReadOnlyList<SignatureBinding>> FindSignatureBindingChangesAsync(
        Solution originalSolution,
        RefactorEditPage page,
        IReadOnlyDictionary<DocumentId, Dictionary<TextSpan, SignatureEdit>> changesByDocument,
        CancellationToken cancellationToken)
    {
        var declarations = new Dictionary<int, List<IMethodSymbol>>();
        var bindings = new List<SignatureBinding>();
        foreach (var (documentId, edits) in changesByDocument)
        {
            var document = page.ValidationSolution.GetDocument(documentId)!;
            var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
            var physicalChanges = page.ProjectedDocuments.GetValueOrDefault(documentId);
            foreach (var (span, edit) in edits)
            {
                var parent = root?.GetAnnotatedNodes(edit.Annotation).SingleOrDefault()?.Parent;
                if (parent is null && root is not null && physicalChanges is not null)
                {
                    // Re-parsing a different linked text can discard the annotations on the planned edits.
                    parent = FindProjectedSignatureParent(root, span.Start, physicalChanges);
                }

                if (edit.CallSite is null)
                {
                    if (!declarations.TryGetValue(edit.MethodIndex, out var updatedDeclarations))
                    {
                        updatedDeclarations = [];
                        declarations.Add(edit.MethodIndex, updatedDeclarations);
                    }

                    if (parent is not null && model is not null &&
                        GetAdjustedSignatureDeclaration(model, parent, cancellationToken) is { } declaration)
                    {
                        updatedDeclarations.Add(declaration);
                    }
                }
                else
                {
                    if (parent is null && edits.Values.Any(other => other.CallSite?.RemovedArgumentsRequiringReview
                            .Any(removed => removed.Contains(span)) == true))
                    {
                        continue;
                    }

                    var target = parent is not null && model is not null
                        ? GetSignatureOperation(model, parent, cancellationToken).Method
                        : null;
                    var candidateReason = target is null && parent is not null && model is not null
                        ? model.GetSymbolInfo(parent, cancellationToken).CandidateReason
                        : CandidateReason.None;
                    bindings.Add(new SignatureBinding(documentId, span, edit.MethodIndex, edit.CallSite.OriginalTarget, target, candidateReason));
                }
            }
        }

        foreach (var (documentId, physicalChanges) in page.ProjectedDocuments)
        {
            bindings.AddRange(await GetAdditionalLinkedBindingsAsync(
                originalSolution.GetDocument(documentId)!, page.ValidationSolution.GetDocument(documentId)!,
                changesByDocument.GetValueOrDefault(documentId), physicalChanges, cancellationToken).ConfigureAwait(false));
        }

        var changes = new List<SignatureBinding>();
        foreach (var binding in bindings)
        {
            if (binding.ActualTarget is not { } target)
            {
                changes.Add(binding with { Status = "unresolved" });
                continue;
            }

            var matchesDeclaration = declarations.TryGetValue(binding.MethodIndex, out var updatedDeclarations)
                ? updatedDeclarations.Any(declaration => SignatureMethodsMatch(target, declaration))
                : SignatureMethodsMatch(target, binding.OriginalTarget);
            if (!matchesDeclaration)
            {
                changes.Add(binding with { Status = "rebound" });
            }
            else if (!SignatureTypeArgumentsMatch(binding.OriginalTarget, target))
            {
                changes.Add(binding with { Status = "type-arguments-changed" });
            }
        }

        return changes;
    }

    private static async Task<IReadOnlyList<SignatureBinding>> GetAdditionalLinkedBindingsAsync(
        Document original,
        Document projected,
        IReadOnlyDictionary<TextSpan, SignatureEdit>? plannedEdits,
        IReadOnlyList<TextChange> physicalChanges,
        CancellationToken cancellationToken)
    {
        var originalRoot = await original.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        var originalModel = await original.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        var projectedRoot = await projected.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        var projectedModel = await projected.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (originalRoot is null || originalModel is null || projectedRoot is null || projectedModel is null)
        {
            return [];
        }

        var bindings = new List<SignatureBinding>();
        foreach (var arguments in originalRoot.DescendantNodes().OfType<ArgumentListSyntax>())
        {
            if (plannedEdits?.ContainsKey(arguments.Span) == true || arguments.Parent is not { } call ||
                GetSignatureOperation(originalModel, call, cancellationToken).Method is not { } originalTarget)
            {
                continue;
            }

            var projectedCall = FindProjectedSignatureParent(projectedRoot, arguments.SpanStart, physicalChanges);
            var target = projectedCall is null ? null : GetSignatureOperation(projectedModel, projectedCall, cancellationToken).Method;
            var candidateReason = target is null && projectedCall is not null
                ? projectedModel.GetSymbolInfo(projectedCall, cancellationToken).CandidateReason
                : CandidateReason.None;
            bindings.Add(new SignatureBinding(original.Id, arguments.Span, -1, originalTarget, target, candidateReason));
        }

        return bindings;
    }

    private static SyntaxNode? FindProjectedSignatureParent(
        SyntaxNode root, int originalOpenParenthesis, IReadOnlyList<TextChange> physicalChanges)
    {
        var position = originalOpenParenthesis;
        foreach (var change in physicalChanges)
        {
            if (change.Span.End <= originalOpenParenthesis)
            {
                position += (change.NewText?.Length ?? 0) - change.Span.Length;
                continue;
            }

            if (change.Span.Start < originalOpenParenthesis)
            {
                return null;
            }

            break;
        }

        var token = root.FindToken(position);
        return token.SpanStart == position && token.IsKind(SyntaxKind.OpenParenToken) &&
               token.Parent is ParameterListSyntax or ArgumentListSyntax
            ? token.Parent.Parent
            : null;
    }

    private static IMethodSymbol? GetAdjustedSignatureDeclaration(
        SemanticModel model, SyntaxNode declaration, CancellationToken cancellationToken)
    {
        return model.GetDeclaredSymbol(declaration, cancellationToken) switch
        {
            IMethodSymbol method => method,
            INamedTypeSymbol type when declaration is TypeDeclarationSyntax =>
                type.InstanceConstructors.FirstOrDefault(constructor => constructor.DeclaringSyntaxReferences.Any(reference =>
                    reference.SyntaxTree == declaration.SyntaxTree && reference.Span == declaration.Span)),
            _ => null
        };
    }

    private static async Task<RefactorEditPage> CreateRefactorEditPageAsync(
        Solution originalSolution,
        Solution changedSolution,
        IEnumerable<DocumentId> changedDocumentIds,
        int pageOffset,
        int maxResults,
        CancellationToken cancellationToken)
    {
        var maximumResults = BoundLimit(maxResults);
        var changes = new List<object>();
        var documents = new List<object>();
        var linkedFileConflicts = new List<RefactorLinkedFileConflict>();
        var validationSolution = changedSolution;
        var projectedDocuments = new Dictionary<DocumentId, TextChange[]>();
        var totalChanges = 0;
        var omittedOversizedEdits = 0;
        var remainingText = MaximumPreviewTextPerPage;
        var pageFull = false;
        var documentsByPhysicalFile = changedDocumentIds.Select(originalSolution.GetDocument).OfType<Document>()
            .OrderBy(document => document.FilePath, PhysicalFilePathComparer)
            .ThenBy(document => document.Project.FilePath, PhysicalFilePathComparer)
            .ThenBy(document => document.Id.Id)
            .GroupBy(document => document.FilePath is { } path ? Path.GetFullPath(path) : document.Id.Id.ToString("D"),
                PhysicalFilePathComparer);
        var linkedDocumentsByPath = originalSolution.Projects.SelectMany(project => project.Documents)
            .Where(document => document.FilePath is not null)
            .ToLookup(document => Path.GetFullPath(document.FilePath!), PhysicalFilePathComparer);
        foreach (var sameFile in documentsByPhysicalFile)
        {
            var original = sameFile.First();
            var changed = changedSolution.GetDocument(original.Id)
                ?? throw new InvalidOperationException("The refactor removed a changed document.");
            var originalText = await original.GetTextAsync(cancellationToken).ConfigureAwait(false);
            var changedText = await changed.GetTextAsync(cancellationToken).ConfigureAwait(false);
            var documentChanges = (await changed.GetTextChangesAsync(original, cancellationToken).ConfigureAwait(false))
                .OrderBy(change => change.Span.Start)
                .ToArray();
            var linkedDocuments = original.FilePath is null
                ? []
                : linkedDocumentsByPath[sameFile.Key].Where(document => document.Id != original.Id).ToArray();
            if (linkedDocuments.Length > 0)
            {
                var (mergedChanges, conflict) = await MergeLinkedFileChangesAsync(
                    linkedDocuments, changedSolution, originalText, changedText, documentChanges, cancellationToken).ConfigureAwait(false);
                if (conflict is not null)
                {
                    linkedFileConflicts.Add(new RefactorLinkedFileConflict(sameFile.Key, conflict));
                    continue;
                }

                documentChanges = mergedChanges;
                changedText = originalText.WithChanges(documentChanges);
                foreach (var context in linkedDocuments.Prepend(original))
                {
                    var planned = await changedSolution.GetDocument(context.Id)!.GetTextAsync(cancellationToken).ConfigureAwait(false);
                    if (!planned.ContentEquals(changedText))
                    {
                        validationSolution = validationSolution.WithDocumentText(context.Id, changedText);
                        projectedDocuments.Add(context.Id, documentChanges);
                    }
                }
            }

            documents.Add(new
            {
                projectId = original.Project.Id.Id,
                project = original.Project.Name,
                documentId = original.Id.Id,
                file = original.FilePath,
                changeCount = documentChanges.Length,
                originalChecksum = Convert.ToHexString(originalText.GetChecksum().AsSpan()),
                changedChecksum = Convert.ToHexString(changedText.GetChecksum().AsSpan()),
                editsReturnedSeparately = true
            });

            var documentOffset = Math.Max(0, pageOffset - totalChanges);
            totalChanges += documentChanges.Length;
            for (var index = documentOffset; index < documentChanges.Length && !pageFull; index++)
            {
                var change = documentChanges[index];
                var textLength = (long)change.Span.Length + (change.NewText?.Length ?? 0);
                var oversized = textLength > MaximumSingleEditText;
                var cost = oversized ? 0 : (int)textLength + MaximumExcerptLength;
                if (changes.Count >= maximumResults || cost > remainingText)
                {
                    pageFull = true;
                    break;
                }

                remainingText -= cost;
                omittedOversizedEdits += oversized ? 1 : 0;
                changes.Add(CreateTextEdit(original, change, originalText, oversized));
            }
        }

        return new RefactorEditPage(changes, documents, totalChanges, pageOffset + changes.Count, omittedOversizedEdits,
            linkedFileConflicts, validationSolution, projectedDocuments);
    }

    private static async Task<(TextChange[] Changes, string? Conflict)> MergeLinkedFileChangesAsync(
        IEnumerable<Document> linkedDocuments,
        Solution changedSolution,
        SourceText originalText,
        SourceText changedText,
        IReadOnlyList<TextChange> documentChanges,
        CancellationToken cancellationToken)
    {
        var mergedChanges = documentChanges.ToHashSet();
        foreach (var linkedOriginal in linkedDocuments)
        {
            var linkedOriginalText = await linkedOriginal.GetTextAsync(cancellationToken).ConfigureAwait(false);
            if (!originalText.ContentEquals(linkedOriginalText))
            {
                return ([], "Linked documents have different source snapshots.");
            }

            var linkedChanged = changedSolution.GetDocument(linkedOriginal.Id)
                ?? throw new InvalidOperationException("The refactor removed a linked document.");
            var linkedChangedText = await linkedChanged.GetTextAsync(cancellationToken).ConfigureAwait(false);
            if (!changedText.ContentEquals(linkedChangedText))
            {
                mergedChanges.UnionWith(await linkedChanged.GetTextChangesAsync(linkedOriginal, cancellationToken).ConfigureAwait(false));
            }
        }

        var ordered = mergedChanges.OrderBy(change => change.Span.Start).ToArray();
        if (ordered.Zip(ordered.Skip(1)).Any(pair =>
                pair.First.Span.Start == pair.Second.Span.Start || pair.First.Span.End > pair.Second.Span.Start))
        {
            return ([], "Linked documents require overlapping edits.");
        }

        return (ordered, null);
    }

    private static object CreateTextEdit(Document document, TextChange change, SourceText originalText, bool oversized)
    {
        var line = originalText.Lines.GetLineFromPosition(change.Span.Start);
        return new
        {
            project = document.Project.Name,
            file = document.FilePath,
            start = change.Span.Start,
            length = change.Span.Length,
            line = line.LineNumber + 1,
            column = change.Span.Start - line.Start + 1,
            oldText = oversized ? null : originalText.ToString(change.Span),
            newText = oversized ? null : change.NewText,
            newTextLength = change.NewText?.Length ?? 0,
            omittedDueToSize = oversized,
            excerpt = oversized ? null : Trim(line.ToString().Trim(), MaximumExcerptLength)
        };
    }

    private static IReadOnlyList<DocumentMove> GetDocumentMoves(
        Solution originalSolution, Solution changedSolution, IEnumerable<DocumentId> changedDocumentIds)
    {
        var moves = new Dictionary<string, DocumentMove>(PhysicalFilePathComparer);
        foreach (var documentId in changedDocumentIds)
        {
            var original = originalSolution.GetDocument(documentId);
            var changed = changedSolution.GetDocument(documentId);
            if (original?.FilePath is not { } oldFile || changed is null)
            {
                continue;
            }

            var newFile = changed.FilePath ?? oldFile;
            // Roslyn can update the logical name while leaving the underlying FilePath untouched.
            if (StringComparer.Ordinal.Equals(oldFile, newFile) && original.Name != changed.Name)
            {
                newFile = Path.Combine(Path.GetDirectoryName(oldFile)!, changed.Name);
            }

            if (!StringComparer.Ordinal.Equals(oldFile, newFile))
            {
                moves.TryAdd(oldFile, new DocumentMove(oldFile, newFile));
            }
        }

        return moves.Values.OrderBy(move => move.OldFile, PhysicalFilePathComparer).ToArray();
    }

    /// <summary>
    /// Captures or compares a bounded compiler/analyzer diagnostic baseline.
    /// </summary>
    public async Task<object> GetDiagnosticsDeltaAsync(
        string workspacePath,
        string? baselineToken,
        string? projectName,
        string minimumSeverity,
        bool includeAnalyzers,
        int maxResults,
        CancellationToken cancellationToken)
    {
        var snapshot = await workspaceCache.GetSnapshotAsync(workspacePath, cancellationToken).ConfigureAwait(false);
        var severity = ParseSeverity(minimumSeverity);
        var selectedProjectIds = SelectProjects(snapshot.Solution, projectName).Select(project => project.Id).ToHashSet();
        var current = await CollectDiagnosticRecordsAsync(
            snapshot.Solution,
            selectedProjectIds,
            severity,
            includeAnalyzers,
            cancellationToken,
            includeDeclarationIdentity: true).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(baselineToken))
        {
            var token = Guid.NewGuid().ToString("N");
            var baseline = new DiagnosticBaseline(
                token,
                Path.GetFullPath(workspacePath),
                projectName,
                severity,
                includeAnalyzers,
                DateTimeOffset.UtcNow,
                current);
            diagnosticBaselines[token] = baseline;
            TrimDiagnosticBaselines();
            return Wrap(new
            {
                baselineToken = token,
                capturedAt = baseline.CapturedAt,
                projectName,
                minimumSeverity = severity.ToString(),
                includeAnalyzers,
                diagnosticCount = current.Count,
                counts = CountDiagnostics(current)
            }, current.Count, false, snapshot);
        }

        if (!diagnosticBaselines.TryGetValue(baselineToken, out var stored))
        {
            throw new KeyNotFoundException("The diagnostic baseline token is unknown or has expired.");
        }

        if (!stored.WorkspacePath.Equals(Path.GetFullPath(workspacePath), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(stored.ProjectName, projectName, StringComparison.OrdinalIgnoreCase) ||
            stored.MinimumSeverity != severity ||
            stored.IncludeAnalyzers != includeAnalyzers)
        {
            throw new ArgumentException("The baseline token was captured with different workspace, project, severity, or analyzer options.", nameof(baselineToken));
        }

        var limit = BoundLimit(maxResults);
        var (introducedAll, resolvedAll) = CompareDiagnosticRecords(stored.Diagnostics, current);
        var introduced = introducedAll.Take(limit).ToArray();
        var remaining = Math.Max(0, limit - introduced.Length);
        var resolved = resolvedAll.Take(remaining).ToArray();

        return Wrap(new
        {
            baselineToken,
            capturedAt = stored.CapturedAt,
            comparedAt = DateTimeOffset.UtcNow,
            introduced,
            resolved,
            counts = new
            {
                baseline = stored.Diagnostics.Count,
                current = current.Count,
                introduced = introducedAll.Count,
                resolved = resolvedAll.Count
            }
        }, introduced.Length + resolved.Length, introducedAll.Count > introduced.Length || resolvedAll.Count > resolved.Length, snapshot);
    }

    /// <summary>
    /// Finds test methods that can reach one or more changed source symbols through compiler-bound references.
    /// </summary>
    public async Task<object> GetTestImpactAsync(
        string workspacePath,
        string[]? symbols,
        string[]? documentPaths,
        string? projectName,
        int maxDepth,
        int maxResults,
        CancellationToken cancellationToken)
    {
        if ((symbols is null || symbols.Length == 0) && (documentPaths is null || documentPaths.Length == 0))
        {
            throw new ArgumentException("At least one symbol or document path is required.");
        }

        var snapshot = await workspaceCache.GetSnapshotAsync(workspacePath, cancellationToken).ConfigureAwait(false);
        var seeds = new List<ISymbol>();
        foreach (var query in symbols ?? [])
        {
            seeds.Add(await SymbolResolver.ResolveSingleAsync(snapshot.Solution, query, projectName, cancellationToken).ConfigureAwait(false));
        }

        foreach (var path in documentPaths ?? [])
        {
            var document = FindDocument(SelectProjects(snapshot.Solution, projectName), path);
            var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
            if (root is null || model is null)
            {
                continue;
            }

            seeds.AddRange(root.DescendantNodesAndSelf()
                .Select(node => model.GetDeclaredSymbol(node, cancellationToken))
                .Where(symbol => symbol is not null)
                .Cast<ISymbol>());
        }

        seeds = seeds.GroupBy(SymbolResolver.GetStableId, StringComparer.Ordinal).Select(group => group.First()).ToList();
        var depthLimit = Math.Clamp(maxDepth, 1, 5);
        var resultLimit = BoundLimit(maxResults);
        var visited = new HashSet<string>(seeds.Select(SymbolResolver.GetStableId), StringComparer.Ordinal);
        var queue = new Queue<(ISymbol Symbol, int Depth, IReadOnlyList<string> Path)>();
        foreach (var seed in seeds)
        {
            queue.Enqueue((seed, 0, [SymbolResolver.GetStableId(seed)]));
        }

        var impacted = new Dictionary<string, (IMethodSymbol Method, int Depth, IReadOnlyList<string> Path, SourcePosition Evidence)>(StringComparer.Ordinal);
        var traversedReferences = 0;
        var referencesTruncated = false;
        while (queue.Count > 0 && impacted.Count < resultLimit)
        {
            var (current, depth, path) = queue.Dequeue();
            if (depth >= depthLimit)
            {
                continue;
            }

            var references = await SymbolFinder.FindReferencesAsync(current, snapshot.Solution, cancellationToken: cancellationToken).ConfigureAwait(false);
            var inspected = 0;
            foreach (var reference in references.SelectMany(group => group.Locations))
            {
                if (inspected++ == MaximumTestImpactReferencesPerSymbol)
                {
                    referencesTruncated = true;
                    break;
                }

                traversedReferences++;
                var model = await reference.Document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
                if (model?.GetEnclosingSymbol(reference.Location.SourceSpan.Start, cancellationToken) is not IMethodSymbol caller)
                {
                    continue;
                }

                var callerId = SymbolResolver.GetStableId(caller);
                var callerPath = path.Append(callerId).ToArray();
                var evidence = await CreatePositionAsync(reference.Document, reference.Location, cancellationToken).ConfigureAwait(false);
                if (IsTestProject(snapshot, reference.Document.Project))
                {
                    if (!impacted.TryGetValue(callerId, out var existing) || existing.Depth > depth + 1)
                    {
                        impacted[callerId] = (caller, depth + 1, callerPath, evidence);
                    }
                }

                if (visited.Add(callerId))
                {
                    queue.Enqueue((caller, depth + 1, callerPath));
                }
            }
        }

        var tests = new List<object>();
        foreach (var item in impacted.Values.OrderBy(value => value.Depth).ThenBy(value => SymbolResolver.GetStableId(value.Method), StringComparer.Ordinal).Take(resultLimit))
        {
            tests.Add(new
            {
                symbol = await DescribeSymbolAsync(item.Method, snapshot.Solution, cancellationToken).ConfigureAwait(false),
                depth = item.Depth,
                confidence = HasTestAttribute(item.Method) ? "high" : "medium",
                evidencePath = item.Path,
                reference = item.Evidence
            });
        }

        var seedDescriptors = new List<SymbolDescriptor>(seeds.Count);
        foreach (var seed in seeds)
        {
            seedDescriptors.Add(await DescribeSymbolAsync(seed, snapshot.Solution, cancellationToken).ConfigureAwait(false));
        }

        var data = new
        {
            seeds = seedDescriptors,
            maxDepth = depthLimit,
            tests,
            traversedReferences,
            referencesTruncated,
            limitations = new[]
            {
                "Reflection, runtime discovery, configuration, generated tests, and external test assemblies are not resolved.",
                "A reported test is a static dependency candidate, not proof that the changed behavior executes at runtime."
            }
        };
        return Wrap(data, tests.Count, referencesTruncated || impacted.Count > tests.Count ||
            queue.Any(item => item.Depth < depthLimit), snapshot);
    }

    private static async Task<IReadOnlyList<ISymbol>> GetRenameRelatedSymbolsAsync(
        ISymbol symbol,
        Solution solution,
        CancellationToken cancellationToken)
    {
        var results = new List<ISymbol> { symbol };
        var implementations = await SymbolFinder.FindImplementationsAsync(symbol, solution, cancellationToken: cancellationToken).ConfigureAwait(false);
        results.AddRange(implementations);
        var overrides = await SymbolFinder.FindOverridesAsync(symbol, solution, cancellationToken: cancellationToken).ConfigureAwait(false);
        results.AddRange(overrides);

        if (symbol is IMethodSymbol method)
        {
            results.AddRange(method.ExplicitInterfaceImplementations);
            if (method.OverriddenMethod is not null)
            {
                results.Add(method.OverriddenMethod);
            }
        }
        else if (symbol is IPropertySymbol property)
        {
            results.AddRange(property.ExplicitInterfaceImplementations);
            if (property.OverriddenProperty is not null)
            {
                results.Add(property.OverriddenProperty);
            }
        }

        return results.GroupBy(SymbolResolver.GetStableId, StringComparer.Ordinal).Select(group => group.First()).ToArray();
    }

    private static async Task<IReadOnlyList<(Document Document, TextSpan Span)>> GetRenameLocationsAsync(
        IReadOnlyList<ISymbol> symbols,
        Solution solution,
        CancellationToken cancellationToken)
    {
        var results = new List<(Document Document, TextSpan Span)>();
        foreach (var symbol in symbols)
        {
            foreach (var syntaxReference in symbol.DeclaringSyntaxReferences)
            {
                var document = solution.GetDocument(syntaxReference.SyntaxTree);
                if (document is null)
                {
                    continue;
                }

                var syntax = await syntaxReference.GetSyntaxAsync(cancellationToken).ConfigureAwait(false);
                var identifier = syntax.DescendantTokens().FirstOrDefault(token => token.ValueText.Equals(symbol.Name, StringComparison.Ordinal));
                if (identifier.RawKind != 0)
                {
                    results.Add((document, identifier.Span));
                }
            }

            var references = await SymbolFinder.FindReferencesAsync(symbol, solution, cancellationToken: cancellationToken).ConfigureAwait(false);
            results.AddRange(references.SelectMany(group => group.Locations)
                .Where(location => !location.IsImplicit)
                .Select(location => (location.Document, location.Location.SourceSpan)));
        }

        return results
            .GroupBy(item => $"{item.Document.Id}:{item.Span.Start}:{item.Span.Length}", StringComparer.Ordinal)
            .Select(group => group.First())
            .ToArray();
    }

    private static async Task AddTextualRenameLocationsAsync(
        Solution solution,
        string oldName,
        bool renameInStrings,
        bool renameInComments,
        IDictionary<DocumentId, List<TextSpan>> locations,
        CancellationToken cancellationToken)
    {
        var namePattern = new Regex($@"\b{Regex.Escape(oldName)}\b", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        foreach (var document in solution.Projects.SelectMany(project => project.Documents))
        {
            var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            if (root is null)
            {
                continue;
            }

            foreach (var token in root.DescendantTokens(descendIntoTrivia: true))
            {
                if (renameInStrings && token.IsKind(SyntaxKind.StringLiteralToken))
                {
                    AddMatches(token.Span, token.Text, document.Id, namePattern, locations);
                }

                if (renameInComments)
                {
                    foreach (var trivia in token.LeadingTrivia.Concat(token.TrailingTrivia).Where(trivia =>
                                 trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) ||
                                 trivia.IsKind(SyntaxKind.MultiLineCommentTrivia) ||
                                 trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) ||
                                 trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia)))
                    {
                        AddMatches(trivia.Span, trivia.ToString(), document.Id, namePattern, locations);
                    }
                }
            }
        }
    }

    private static void AddMatches(
        TextSpan containerSpan,
        string text,
        DocumentId documentId,
        Regex pattern,
        IDictionary<DocumentId, List<TextSpan>> locations)
    {
        if (!locations.TryGetValue(documentId, out var spans))
        {
            spans = [];
            locations[documentId] = spans;
        }

        spans.AddRange(pattern.Matches(text).Select(match => new TextSpan(containerSpan.Start + match.Index, match.Length)));
    }

    private static async Task<IReadOnlyList<DiagnosticRecord>> CollectDiagnosticRecordsAsync(
        Solution solution,
        IReadOnlySet<ProjectId> projectIds,
        DiagnosticSeverity minimumSeverity,
        bool includeAnalyzers,
        CancellationToken cancellationToken,
        bool includeDeclarationIdentity = false)
    {
        var results = new List<DiagnosticRecord>();
        foreach (var project in solution.Projects.Where(project => projectIds.Contains(project.Id) && project.Language == LanguageNames.CSharp))
        {
            var compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
            if (compilation is null)
            {
                continue;
            }

            var analyzers = includeAnalyzers
                ? project.AnalyzerReferences.SelectMany(reference => reference.GetAnalyzers(project.Language)).ToImmutableArray()
                : [];
            var diagnostics = await GetProjectDiagnosticsAsync(
                compilation, project, analyzers, includeSuppressed: false, cancellationToken).ConfigureAwait(false);

            var semanticModels = new Dictionary<SyntaxTree, SemanticModel>();
            foreach (var (diagnostic, _) in diagnostics.Where(item => item.Diagnostic.Severity >= minimumSeverity))
            {
                var location = diagnostic.Location;
                var lineSpan = location.GetLineSpan();
                var span = location.SourceSpan;
                var source = location.SourceTree?.GetText(cancellationToken);
                var anchor = source is null ? null : source.ToString(new TextSpan(span.Start, Math.Min(span.Length, 160)));
                string? declaration = null;
                if (includeDeclarationIdentity && location.SourceTree is { } tree && span.Start < tree.Length && compilation.ContainsSyntaxTree(tree))
                {
                    if (!semanticModels.TryGetValue(tree, out var model))
                    {
                        model = compilation.GetSemanticModel(tree);
                        semanticModels.Add(tree, model);
                    }

                    declaration = GetDiagnosticDeclarationIdentity(model, span.Start, cancellationToken);
                }

                results.Add(new DiagnosticRecord(
                    project.Name,
                    diagnostic.Id,
                    diagnostic.Severity,
                    diagnostic.GetMessage(),
                    lineSpan.Path,
                    location.IsInSource ? lineSpan.StartLinePosition.Line + 1 : null,
                    location.IsInSource ? lineSpan.StartLinePosition.Character + 1 : null,
                    project.FilePath,
                    anchor,
                    declaration));
            }
        }

        return OrderDiagnosticRecords(results);
    }

    private static string? GetDiagnosticDeclarationIdentity(SemanticModel model, int position, CancellationToken cancellationToken)
    {
        var token = model.SyntaxTree.GetRoot(cancellationToken).FindToken(position, findInsideTrivia: true);
        var owner = token.Parent?.AncestorsAndSelf()
            .Where(node => node is MemberDeclarationSyntax or LocalFunctionStatementSyntax or AccessorDeclarationSyntax ||
                           node is VariableDeclaratorSyntax { Parent.Parent: BaseFieldDeclarationSyntax })
            .Select(node => model.GetDeclaredSymbol(node, cancellationToken))
            .FirstOrDefault(symbol => symbol is not null)
            ?? model.GetEnclosingSymbol(position, cancellationToken);

        return owner is IMethodSymbol { MethodKind: MethodKind.LocalFunction, ContainingSymbol: { } containing }
            ? $"{SymbolResolver.GetStableId(containing)}/{SymbolResolver.GetStableId(owner)}"
            : owner is null ? null : SymbolResolver.GetStableId(owner);
    }

    private static DiagnosticRecord[] OrderDiagnosticRecords(IEnumerable<DiagnosticRecord> results)
    {
        return results.OrderByDescending(record => record.SeverityLevel)
            .ThenBy(record => record.Project, StringComparer.Ordinal)
            .ThenBy(record => record.File, StringComparer.OrdinalIgnoreCase)
            .ThenBy(record => record.Line)
            .ThenBy(record => record.Column)
            .ToArray();
    }

    private static (IReadOnlyList<DiagnosticRecord> Introduced, IReadOnlyList<DiagnosticRecord> Resolved)
        CompareDiagnosticRecords(IReadOnlyList<DiagnosticRecord> before, IReadOnlyList<DiagnosticRecord> current)
    {
        var beforeGroups = before.ToLookup(record => record.Identity);
        var currentGroups = current.ToLookup(record => record.Identity);
        var introduced = new List<DiagnosticRecord>();
        var resolved = new List<DiagnosticRecord>();
        foreach (var identity in beforeGroups.Select(group => group.Key).Union(currentGroups.Select(group => group.Key)))
        {
            var oldGroup = beforeGroups[identity];
            var currentGroup = currentGroups[identity];
            var unmatchedOld = SubtractDiagnosticPositions(oldGroup, currentGroup);
            var unmatchedCurrent = SubtractDiagnosticPositions(currentGroup, oldGroup);

            // After matching unchanged positions, each remaining matching source anchor accounts for one moved occurrence.
            var movedCount = Math.Min(unmatchedOld.Count, unmatchedCurrent.Count);
            introduced.AddRange(unmatchedCurrent.Skip(movedCount));
            resolved.AddRange(unmatchedOld.Skip(movedCount));
        }

        return (OrderDiagnosticRecords(introduced), OrderDiagnosticRecords(resolved));
    }

    private static List<DiagnosticRecord> SubtractDiagnosticPositions(
        IEnumerable<DiagnosticRecord> occurrences,
        IEnumerable<DiagnosticRecord> otherOccurrences)
    {
        var positions = otherOccurrences.GroupBy(record => (record.Line, record.Column))
            .ToDictionary(group => group.Key, group => group.Count());
        var unmatched = new List<DiagnosticRecord>();
        foreach (var record in occurrences)
        {
            var position = (record.Line, record.Column);
            if (positions.GetValueOrDefault(position) > 0)
            {
                positions[position]--;
            }
            else
            {
                unmatched.Add(record);
            }
        }

        return unmatched;
    }

    private void TrimDiagnosticBaselines()
    {
        foreach (var baseline in diagnosticBaselines.Values
                     .OrderByDescending(item => item.CapturedAt)
                     .Skip(MaximumDiagnosticBaselines))
        {
            diagnosticBaselines.TryRemove(baseline.Token, out _);
        }
    }

    private static IReadOnlyDictionary<string, int> CountDiagnostics(IEnumerable<DiagnosticRecord> diagnostics)
    {
        return diagnostics.GroupBy(record => record.Severity)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
    }

    private static bool HasTestAttribute(IMethodSymbol method)
    {
        return method.GetAttributes().Any(attribute => attribute.AttributeClass?.Name is
            "FactAttribute" or "TheoryAttribute" or "TestAttribute" or "TestCaseAttribute" or "TestMethodAttribute" or "DataTestMethodAttribute");
    }

    private sealed record RefactorEditPage(
        IReadOnlyList<object> Changes,
        IReadOnlyList<object> Documents,
        int TotalChanges,
        int NextOffset,
        int OmittedOversizedEdits,
        IReadOnlyList<RefactorLinkedFileConflict> LinkedFileConflicts,
        Solution ValidationSolution,
        IReadOnlyDictionary<DocumentId, TextChange[]> ProjectedDocuments)
    {
        public bool HasMore => NextOffset < TotalChanges;

        public bool Truncated => Changes.Count < TotalChanges || OmittedOversizedEdits > 0;
    }

    private sealed record DocumentMove(string OldFile, string NewFile);

    private sealed record RefactorLinkedFileConflict(string File, string Reason);

    private sealed record SignatureCallSite(
        TextSpan Span,
        int MethodIndex,
        IMethodSymbol OriginalTarget,
        bool Rewrite,
        bool IsReducedExtension,
        IReadOnlyList<SignatureArgumentBinding> Bindings,
        IReadOnlyList<TextSpan> RemovedArgumentsRequiringReview);

    private sealed record SignatureArgumentBinding(IParameterSymbol Parameter, bool IsExpanded);

    private sealed record SignatureEdit(int MethodIndex, SignatureCallSite? CallSite = null)
    {
        public SyntaxAnnotation Annotation { get; } = new();
    }

    private sealed record SignatureBinding(
        DocumentId DocumentId,
        TextSpan Span,
        int MethodIndex,
        IMethodSymbol OriginalTarget,
        IMethodSymbol? ActualTarget,
        CandidateReason CandidateReason,
        string? Status = null);

    private sealed record DiagnosticBaseline(
        string Token,
        string WorkspacePath,
        string? ProjectName,
        DiagnosticSeverity MinimumSeverity,
        bool IncludeAnalyzers,
        DateTimeOffset CapturedAt,
        IReadOnlyList<DiagnosticRecord> Diagnostics);

    private sealed record DiagnosticRecord(
        string Project,
        string Id,
        [property: JsonIgnore] DiagnosticSeverity SeverityLevel,
        string Message,
        string? File,
        int? Line,
        int? Column,
        [property: JsonIgnore] string? ProjectPath,
        [property: JsonIgnore] string? Anchor,
        [property: JsonIgnore] string? Declaration)
    {
        public string Severity => SeverityLevel.ToString();

        public string StableKey => $"{Project}|{Id}|{Severity}|{Message}|{File}|{Line}|{Column}";

        [JsonIgnore]
        public (string Project, string? ProjectPath, string Id, DiagnosticSeverity Severity, string Message, string? File, string? Anchor, string? Declaration)
            Identity => (Project, ProjectPath, Id, SeverityLevel, Message, File, Anchor, Declaration);
    }
}
