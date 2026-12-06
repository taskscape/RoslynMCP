using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace CSharpMcp.Analysis;

/// <summary>
/// Provides source, event, attribute, dependency-injection, and construction intelligence.
/// </summary>
internal sealed partial class RoslynAnalysisService
{
    /// <summary>
    /// Returns bounded original source declarations for a batch of symbols without failing the whole batch.
    /// </summary>
    public async Task<object> GetSymbolSourceAsync(
        string workspacePath,
        string[] symbolQueries,
        string? projectName,
        bool includeBody,
        int maxLines,
        int maxCharacters,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(symbolQueries);
        if (symbolQueries.Length is < 1 or > 50)
        {
            throw new ArgumentOutOfRangeException(nameof(symbolQueries), "Provide between 1 and 50 symbol queries.");
        }

        var snapshot = await workspaceCache.GetSnapshotAsync(workspacePath, cancellationToken).ConfigureAwait(false);
        var lineLimit = Math.Clamp(maxLines, 1, 500);
        var characterLimit = Math.Clamp(maxCharacters, 200, 50_000);
        var results = new List<object>();
        foreach (var query in symbolQueries)
        {
            try
            {
                var candidates = await SymbolResolver.ResolveManyAsync(snapshot.Solution, query, projectName, cancellationToken).ConfigureAwait(false);
                if (candidates.Count == 0)
                {
                    results.Add(new { query, status = "notFound" });
                    continue;
                }

                if (candidates.Count > 1)
                {
                    results.Add(new
                    {
                        query,
                        status = "ambiguous",
                        candidates = candidates.Take(20).Select(SymbolResolver.GetStableId).ToArray()
                    });
                    continue;
                }

                var symbol = candidates[0];
                if (symbol.DeclaringSyntaxReferences.Length == 0)
                {
                    results.Add(new
                    {
                        query,
                        status = "metadata",
                        symbol = await DescribeSymbolAsync(symbol, snapshot.Solution, cancellationToken).ConfigureAwait(false)
                    });
                    continue;
                }

                var declarations = new List<object>();
                foreach (var syntaxReference in symbol.DeclaringSyntaxReferences.Take(10))
                {
                    var syntax = await syntaxReference.GetSyntaxAsync(cancellationToken).ConfigureAwait(false);
                    var document = snapshot.Solution.GetDocument(syntax.SyntaxTree);
                    if (document is null)
                    {
                        continue;
                    }

                    var text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
                    var sourceSpan = includeBody ? syntax.FullSpan : GetSignatureSpan(syntax);
                    var source = text.ToString(sourceSpan);
                    var lines = source.ReplaceLineEndings("\n").Split('\n');
                    var bounded = string.Join(Environment.NewLine, lines.Take(lineLimit));
                    var truncated = lines.Length > lineLimit || bounded.Length > characterLimit;
                    declarations.Add(new
                    {
                        location = await CreatePositionAsync(document, syntax.GetLocation(), cancellationToken).ConfigureAwait(false),
                        source = Trim(bounded, characterLimit),
                        includeBody,
                        truncated
                    });
                }

                results.Add(new
                {
                    query,
                    status = declarations.Count == 0 ? "unsupportedKind" : "ok",
                    symbol = await DescribeSymbolAsync(symbol, snapshot.Solution, cancellationToken).ConfigureAwait(false),
                    declarations
                });
            }
            catch (InvalidOperationException exception)
            {
                results.Add(new { query, status = "ambiguous", message = exception.Message });
            }
        }

        return Wrap(new { includeBody, maxLines = lineLimit, maxCharacters = characterLimit, items = results }, results.Count, false, snapshot);
    }

    /// <summary>
    /// Finds event subscriptions, unsubscriptions, and raises with resolved handlers when available.
    /// </summary>
    public async Task<object> GetEventFlowAsync(
        string workspacePath,
        string symbolQuery,
        string? projectName,
        string? actions,
        int maxResults,
        CancellationToken cancellationToken)
    {
        var snapshot = await workspaceCache.GetSnapshotAsync(workspacePath, cancellationToken).ConfigureAwait(false);
        var symbol = await SymbolResolver.ResolveSingleAsync(snapshot.Solution, symbolQuery, projectName, cancellationToken).ConfigureAwait(false);
        if (symbol is not IEventSymbol eventSymbol)
        {
            throw new ArgumentException("event_flow requires an event symbol.", nameof(symbolQuery));
        }

        var requestedActions = ParseFilters(actions, ["subscribe", "unsubscribe", "raise", "reference"], nameof(actions));
        var references = await SymbolFinder.FindReferencesAsync(eventSymbol, snapshot.Solution, cancellationToken).ConfigureAwait(false);
        var candidates = references.SelectMany(group => group.Locations)
            .OrderBy(location => location.Document.FilePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(location => location.Location.SourceSpan.Start)
            .ToArray();
        var limit = BoundLimit(maxResults);
        var results = new List<object>();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var truncated = false;
        foreach (var reference in candidates)
        {
            var root = await reference.Document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            var model = await reference.Document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
            var node = root?.FindNode(reference.Location.SourceSpan, getInnermostNodeForTie: true);
            if (node is null || model is null)
            {
                continue;
            }

            var (action, handler) = ClassifyEventReference(node, model, reference.Location.SourceSpan, cancellationToken);
            if (requestedActions.Count > 0 && !requestedActions.Contains(action))
            {
                continue;
            }

            if (results.Count == limit)
            {
                truncated = true;
                break;
            }

            results.Add(new
            {
                action,
                handler = handler is null
                    ? null
                    : await DescribeSymbolAsync(handler, snapshot.Solution, cancellationToken).ConfigureAwait(false),
                location = await CreatePositionAsync(reference.Document, reference.Location, cancellationToken).ConfigureAwait(false)
            });
            Increment(counts, action);
        }

        return Wrap(new
        {
            @event = await DescribeSymbolAsync(eventSymbol, snapshot.Solution, cancellationToken).ConfigureAwait(false),
            actions = results,
            counts
        }, results.Count, truncated, snapshot);
    }

    private static (string Action, ISymbol? Handler) ClassifyEventReference(
        SyntaxNode node,
        SemanticModel model,
        TextSpan reference,
        CancellationToken cancellationToken)
    {
        foreach (var ancestor in node.AncestorsAndSelf().Where(candidate =>
                     candidate is AssignmentExpressionSyntax or InvocationExpressionSyntax or ConditionalAccessExpressionSyntax))
        {
            switch (model.GetOperation(ancestor, cancellationToken))
            {
                case IEventAssignmentOperation assignment when IsEventReferenceAt(assignment.EventReference, reference):
                    return (assignment.Adds ? "subscribe" : "unsubscribe", ResolveDelegateTarget(assignment.HandlerValue));
                case IInvocationOperation { TargetMethod.MethodKind: MethodKind.DelegateInvoke } invocation
                    when IsEventReferenceAt(invocation.Instance, reference):
                case IConditionalAccessOperation
                {
                    WhenNotNull: IInvocationOperation { TargetMethod.MethodKind: MethodKind.DelegateInvoke }
                } conditional when IsEventReferenceAt(conditional.Operation, reference):
                    return ("raise", null);
            }
        }

        return ("reference", null);
    }

    private static bool IsEventReferenceAt(IOperation? operation, TextSpan reference) => operation switch
    {
        IEventReferenceOperation { Syntax: MemberAccessExpressionSyntax member } => member.Name.Span == reference,
        IEventReferenceOperation { Syntax: MemberBindingExpressionSyntax binding } => binding.Name.Span == reference,
        IEventReferenceOperation eventReference => eventReference.Syntax.Span == reference,
        IParenthesizedOperation parenthesized => IsEventReferenceAt(parenthesized.Operand, reference),
        IConversionOperation conversion => IsEventReferenceAt(conversion.Operand, reference),
        _ => false
    };

    /// <summary>
    /// Finds symbols decorated with one attribute and reports constructor arguments and named arguments.
    /// </summary>
    public async Task<object> GetAttributeUsageAsync(
        string workspacePath,
        string attributeQuery,
        string? projectName,
        string? targetKinds,
        bool includeInherited,
        bool includeMigrationGroups,
        int maxResults,
        CancellationToken cancellationToken)
    {
        var snapshot = await workspaceCache.GetSnapshotAsync(workspacePath, cancellationToken).ConfigureAwait(false);
        var symbol = await ResolveNamedTypeIncludingMetadataAsync(
            snapshot.Solution, attributeQuery, projectName, cancellationToken).ConfigureAwait(false);
        if (symbol is not INamedTypeSymbol attributeType || !InheritsFrom(attributeType, "System.Attribute"))
        {
            throw new ArgumentException("attribute_usage requires an attribute type.", nameof(attributeQuery));
        }

        var kinds = ParseSymbolKinds(targetKinds);
        var references = await SymbolFinder.FindReferencesAsync(attributeType, snapshot.Solution, cancellationToken).ConfigureAwait(false);
        var locations = references.SelectMany(group => group.Locations)
            .OrderBy(location => location.Document.FilePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(location => location.Location.SourceSpan.Start)
            .ToArray();
        var limit = BoundLimit(maxResults);
        var applications = new List<AttributeApplication>();
        var visitedApplications = new HashSet<(DocumentId Document, TextSpan Span)>();
        foreach (var location in locations)
        {
            var root = await location.Document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            var model = await location.Document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
            var node = root?.FindNode(location.Location.SourceSpan, getInnermostNodeForTie: true);
            var attribute = node?.AncestorsAndSelf().OfType<AttributeSyntax>().FirstOrDefault();
            if (attribute is null || model is null || !visitedApplications.Add((location.Document.Id, attribute.Span)))
            {
                continue;
            }

            var boundApplications = FindAttributeApplications(attribute, model, cancellationToken)
                .Where(application => kinds.Count == 0 || kinds.Contains(application.Target.Kind))
                .Where(application => application.Data.AttributeClass is { } appliedType &&
                                      SymbolEqualityComparer.Default.Equals(appliedType.OriginalDefinition, attributeType.OriginalDefinition))
                .ToArray();
            if (boundApplications.Length == 0)
            {
                continue;
            }

            var arguments = attribute.ArgumentList?.Arguments.Select(argument => new AttributeArgumentDescriptor(
                argument.NameEquals?.Name.Identifier.ValueText ?? argument.NameColon?.Name.Identifier.ValueText,
                Trim(argument.Expression.ToString(), MaximumExcerptLength),
                model.GetTypeInfo(argument.Expression, cancellationToken).Type?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                model.GetConstantValue(argument.Expression, cancellationToken) is { HasValue: true } constant
                    ? constant.Value?.ToString()
                    : null)).ToArray() ?? [];
            var position = await CreatePositionAsync(location.Document, attribute.GetLocation(), cancellationToken).ConfigureAwait(false);
            foreach (var (target, data) in boundApplications)
            {
                applications.Add(new AttributeApplication(target, data, arguments, position, InheritedFrom: null));
            }
        }

        var directCount = applications.Count;
        var (inherited, allowMultiple) = GetAttributeInheritance(attributeType);
        if (includeInherited && inherited)
        {
            foreach (var direct in applications.ToArray())
            {
                var inheritedTargets = direct.Target switch
                {
                    INamedTypeSymbol namedType => (await SymbolFinder.FindDerivedClassesAsync(
                        namedType, snapshot.Solution, cancellationToken: cancellationToken).ConfigureAwait(false)).Cast<ISymbol>(),
                    IMethodSymbol or IPropertySymbol or IEventSymbol => await SymbolFinder.FindOverridesAsync(
                        direct.Target, snapshot.Solution, cancellationToken: cancellationToken).ConfigureAwait(false),
                    _ => []
                };
                foreach (var inheritedTarget in inheritedTargets.Distinct(SymbolEqualityComparer.Default))
                {
                    if (kinds.Count > 0 && !kinds.Contains(inheritedTarget.Kind) ||
                        !allowMultiple && HasCloserAttribute(inheritedTarget, direct.Target, attributeType))
                    {
                        continue;
                    }

                    var sourceLocation = inheritedTarget.Locations.FirstOrDefault(static item => item.IsInSource);
                    var document = sourceLocation?.SourceTree is null ? null : snapshot.Solution.GetDocument(sourceLocation.SourceTree);
                    var position = document is null || sourceLocation is null
                        ? null
                        : await CreatePositionAsync(document, sourceLocation, cancellationToken).ConfigureAwait(false);
                    applications.Add(new AttributeApplication(
                        inheritedTarget,
                        direct.Data,
                        direct.Arguments,
                        position,
                        direct.Target));
                }
            }
        }

        var ordered = applications
            .OrderBy(item => item.Location?.File, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Location?.Line)
            .ThenBy(item => item.Location?.Column)
            .ToArray();
        var results = new List<object>();
        foreach (var application in ordered.Take(limit))
        {
            results.Add(new
            {
                target = await DescribeSymbolAsync(application.Target, snapshot.Solution, cancellationToken).ConfigureAwait(false),
                constructor = application.Data.AttributeConstructor is { } constructor
                    ? await DescribeSymbolAsync(constructor, snapshot.Solution, cancellationToken).ConfigureAwait(false)
                    : null,
                application.Arguments,
                application.Location,
                inherited = application.InheritedFrom is not null,
                inheritedFrom = application.InheritedFrom is null
                    ? null
                    : await DescribeSymbolAsync(application.InheritedFrom, snapshot.Solution, cancellationToken).ConfigureAwait(false)
            });
        }

        var isObsoleteAttribute = attributeType.ToDisplayString() == "System.ObsoleteAttribute" ||
            InheritsFrom(attributeType, "System.ObsoleteAttribute");
        var migrationGroups = includeMigrationGroups && isObsoleteAttribute
            ? applications.GroupBy(GetObsoleteMigrationKey)
                .Select(group => new
                {
                    group.Key.Message,
                    group.Key.IsError,
                    targetCount = group.Select(item => SymbolResolver.GetStableId(item.Target)).Distinct(StringComparer.Ordinal).Count(),
                    targets = group.Take(limit).Select(item => SymbolResolver.GetStableId(item.Target)).ToArray()
                })
                .OrderByDescending(group => group.IsError)
                .ThenBy(group => group.Message, StringComparer.Ordinal)
                .ToArray()
            : null;

        return Wrap(new
        {
            attribute = await DescribeSymbolAsync(attributeType, snapshot.Solution, cancellationToken).ConfigureAwait(false),
            includeInherited,
            directCount,
            inheritedCount = applications.Count - directCount,
            usages = results,
            migrationGroups
        }, results.Count, ordered.Length > results.Count, snapshot);
    }

    /// <summary>
    /// Reads the inherited setting from AttributeUsageAttribute; the CLR default is inherited.
    /// </summary>
    private static (bool Inherited, bool AllowMultiple) GetAttributeInheritance(INamedTypeSymbol attributeType)
    {
        for (var current = attributeType; current is not null; current = current.BaseType)
        {
            var usage = current.GetAttributes().FirstOrDefault(item =>
                item.AttributeClass?.ToDisplayString() == "System.AttributeUsageAttribute");
            if (usage is not null)
            {
                return (
                    usage.NamedArguments.FirstOrDefault(item => item.Key == nameof(AttributeUsageAttribute.Inherited)).Value.Value as bool? ?? true,
                    usage.NamedArguments.FirstOrDefault(item => item.Key == nameof(AttributeUsageAttribute.AllowMultiple)).Value.Value as bool? ?? false);
            }
        }

        return (true, false);
    }

    private static bool HasCloserAttribute(ISymbol target, ISymbol ancestor, INamedTypeSymbol attributeType)
    {
        for (var current = target; current is not null &&
             !SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, ancestor.OriginalDefinition);
             current = current is INamedTypeSymbol type ? type.BaseType : GetOverriddenSymbol(current))
        {
            if (current.GetAttributes().Any(attribute => SymbolEqualityComparer.Default.Equals(
                    attribute.AttributeClass?.OriginalDefinition, attributeType.OriginalDefinition)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Resolves source attributes normally and falls back to compilation metadata for framework attributes.
    /// </summary>
    private static async Task<INamedTypeSymbol?> ResolveNamedTypeIncludingMetadataAsync(
        Solution solution,
        string query,
        string? projectName,
        CancellationToken cancellationToken)
    {
        try
        {
            return await SymbolResolver.ResolveSingleAsync(solution, query, projectName, cancellationToken).ConfigureAwait(false) as INamedTypeSymbol;
        }
        catch (InvalidOperationException) when (query.StartsWith("T:", StringComparison.Ordinal) || !query.Contains(':', StringComparison.Ordinal))
        {
            var metadataName = query.StartsWith("T:", StringComparison.Ordinal) ? query[2..] : query;
            foreach (var project in SelectProjects(solution, projectName))
            {
                var compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
                var type = compilation?.GetTypeByMetadataName(metadataName);
                if (type is not null)
                {
                    return type;
                }
            }

            return null;
        }
    }

    /// <summary>
    /// Groups ObsoleteAttribute applications by the migration message and error severity encoded in constructor arguments.
    /// </summary>
    private static (string? Message, bool IsError) GetObsoleteMigrationKey(AttributeApplication application)
    {
        var arguments = application.Data.ConstructorArguments;
        var message = arguments.Length > 0 ? arguments[0].Value as string : null;
        var isError = arguments.Length > 1 && arguments[1].Value is true;
        return (message, isError);
    }

    /// <summary>
    /// Finds Microsoft DI and convention-shaped service registrations with explicit confidence.
    /// </summary>
    public async Task<object> GetDependencyInjectionMapAsync(
        string workspacePath,
        string? projectName,
        string? serviceSymbol,
        string? lifetimes,
        int maxResults,
        CancellationToken cancellationToken)
    {
        var snapshot = await workspaceCache.GetSnapshotAsync(workspacePath, cancellationToken).ConfigureAwait(false);
        INamedTypeSymbol? serviceType = null;
        if (!string.IsNullOrWhiteSpace(serviceSymbol))
        {
            serviceType = await SymbolResolver.ResolveSingleAsync(snapshot.Solution, serviceSymbol, projectName, cancellationToken).ConfigureAwait(false) as INamedTypeSymbol
                ?? throw new ArgumentException("serviceSymbol must resolve to a named type.", nameof(serviceSymbol));
        }

        var lifetimeFilter = ParseFilters(lifetimes, ["singleton", "scoped", "transient", "unknown"], nameof(lifetimes));
        var limit = BoundLimit(maxResults);
        var registrations = await FindDiRegistrationsAsync(snapshot.Solution, projectName,
            (service, _, lifetime) => (serviceType is null || SymbolEqualityComparer.Default.Equals(service, serviceType)) &&
                (lifetimeFilter.Count == 0 || lifetimeFilter.Contains(lifetime)),
            limit + 1, cancellationToken).ConfigureAwait(false);
        var results = new List<object>();
        foreach (var registration in registrations.Take(limit))
        {
            results.Add(new
            {
                registration.Lifetime,
                service = registration.ServiceType is null
                    ? null
                    : await DescribeSymbolAsync(registration.ServiceType, snapshot.Solution, cancellationToken).ConfigureAwait(false),
                implementation = registration.ImplementationType is null
                    ? null
                    : await DescribeSymbolAsync(registration.ImplementationType, snapshot.Solution, cancellationToken).ConfigureAwait(false),
                registration.FactoryExpression,
                method = SymbolResolver.GetStableId(registration.RegistrationMethod),
                registration.Confidence,
                registration.Shape,
                registration.Location
            });
        }

        return Wrap(new
        {
            serviceFilter = serviceType is null ? null : SymbolResolver.GetStableId(serviceType),
            registrations = results,
            limitation = "Compiler-bound invocation shapes are exact; custom registration extensions and runtime container mutation remain convention evidence."
        }, results.Count, registrations.Count > limit, snapshot);
    }

    /// <summary>
    /// Reports constructors, factories, required members, DI registrations, and accessibility from one project.
    /// </summary>
    public async Task<object> GetConstructionOptionsAsync(
        string workspacePath,
        string symbolQuery,
        string? projectName,
        string? fromProject,
        int maxResults,
        CancellationToken cancellationToken)
    {
        var snapshot = await workspaceCache.GetSnapshotAsync(workspacePath, cancellationToken).ConfigureAwait(false);
        var symbol = await SymbolResolver.ResolveSingleAsync(snapshot.Solution, symbolQuery, projectName, cancellationToken).ConfigureAwait(false);
        if (symbol is not INamedTypeSymbol type)
        {
            throw new ArgumentException("construction_options requires a named type.", nameof(symbolQuery));
        }

        var reachabilityProject = string.IsNullOrWhiteSpace(fromProject)
            ? type.DeclaringSyntaxReferences.Select(reference => snapshot.Solution.GetDocument(reference.SyntaxTree)?.Project)
                .FirstOrDefault(project => project is not null) ?? SelectProjects(snapshot.Solution, projectName).FirstOrDefault()
            : SelectProjects(snapshot.Solution, fromProject).Single();
        var reachabilityCompilation = reachabilityProject is null
            ? null
            : await reachabilityProject.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
        var requiredMembers = GetRequiredMembers(type);
        var requiredMemberIds = requiredMembers.Select(member => member.id).ToArray();
        var constructors = new List<object>();
        foreach (var constructor in type.InstanceConstructors)
        {
            var accessibility = GetConstructionAccessibility(constructor, reachabilityCompilation);
            var setsRequiredMembers = constructor.GetAttributes().Any(attribute =>
                attribute.AttributeClass?.ToDisplayString() == "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute");
            constructors.Add(new
            {
                symbol = await DescribeSymbolAsync(constructor, snapshot.Solution, cancellationToken).ConfigureAwait(false),
                constructor.IsImplicitlyDeclared,
                accessibleFromProject = accessibility == "accessible",
                accessibilityFromProject = accessibility,
                setsRequiredMembers,
                requiredMemberIds = setsRequiredMembers ? [] : requiredMemberIds,
                parameters = constructor.Parameters.Select(DescribeParameter).ToArray()
            });
        }

        var resultLimit = BoundLimit(maxResults);
        var factoryMethods = await FindFactoryMethodsAsync(snapshot.Solution, type, resultLimit + 1, cancellationToken).ConfigureAwait(false);
        var factories = new List<object>();
        foreach (var method in factoryMethods.Take(resultLimit))
        {
            var accessibility = GetConstructionAccessibility(method, reachabilityCompilation);
            factories.Add(new
            {
                symbol = await DescribeSymbolAsync(method, snapshot.Solution, cancellationToken).ConfigureAwait(false),
                accessibleFromProject = accessibility == "accessible",
                accessibilityFromProject = accessibility,
                parameters = method.Parameters.Select(DescribeParameter).ToArray()
            });
        }

        var matchingRegistrations = await FindDiRegistrationsAsync(snapshot.Solution, projectName: null,
            (service, implementation, _) => SymbolEqualityComparer.Default.Equals(service, type) ||
                SymbolEqualityComparer.Default.Equals(implementation, type),
            resultLimit + 1, cancellationToken).ConfigureAwait(false);
        var registrations = matchingRegistrations.Take(resultLimit)
            .Select(registration => new
            {
                registration.Lifetime,
                service = registration.ServiceType is null ? null : SymbolResolver.GetStableId(registration.ServiceType),
                implementation = registration.ImplementationType is null ? null : SymbolResolver.GetStableId(registration.ImplementationType),
                registration.Shape,
                registration.Confidence,
                registration.Location
            })
            .ToArray();
        return Wrap(new
        {
            type = await DescribeSymbolAsync(type, snapshot.Solution, cancellationToken).ConfigureAwait(false),
            fromProject = reachabilityProject?.Name,
            constructors,
            factories,
            dependencyInjectionRegistrations = registrations,
            requiredMembers
        }, constructors.Count + factories.Count + registrations.Length + requiredMembers.Length,
            factoryMethods.Count > resultLimit || matchingRegistrations.Count > resultLimit, snapshot);
    }

    private static RequiredMember[] GetRequiredMembers(INamedTypeSymbol type)
    {
        var members = new Dictionary<string, RequiredMember>(StringComparer.Ordinal);
        for (var current = type; current is not null; current = current.BaseType)
        {
            foreach (var member in current.GetMembers().Where(member => member is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true }))
            {
                members.TryAdd(member.Name, new RequiredMember(SymbolResolver.GetStableId(member),
                    SymbolResolver.GetDisplay(member), member.DeclaredAccessibility.ToString()));
            }
        }

        return members.Values.ToArray();
    }

    private sealed record RequiredMember(string id, string display, string accessibility);

    private static string GetConstructionAccessibility(IMethodSymbol method, Compilation? caller)
    {
        if (caller is null)
        {
            return "unreachable";
        }

        var definingAssembly = method.ContainingAssembly;
        var assembly = SymbolEqualityComparer.Default.Equals(caller.Assembly, definingAssembly)
            ? caller.Assembly
            : caller.SourceModule.ReferencedAssemblySymbols.FirstOrDefault(candidate => candidate.Identity.Equals(definingAssembly.Identity));
        if (assembly is null)
        {
            return "unreachable";
        }

        var containingType = assembly.GetTypeByMetadataName(SymbolResolver.GetMetadataName(method.ContainingType)!);
        var memberId = SymbolResolver.GetStableId(method.OriginalDefinition);
        var member = containingType?.GetMembers(method.Name).OfType<IMethodSymbol>()
            .FirstOrDefault(candidate => SymbolResolver.GetStableId(candidate) == memberId);
        return member is not null && caller.IsSymbolAccessibleWithin(member, caller.Assembly)
            ? "accessible"
            : "inaccessible";
    }

    private static async Task<IReadOnlyList<IMethodSymbol>> FindFactoryMethodsAsync(
        Solution solution,
        INamedTypeSymbol type,
        int maxResults,
        CancellationToken cancellationToken)
    {
        var factories = new List<IMethodSymbol>();
        foreach (var document in SelectProjects(solution, projectName: null).SelectMany(project => project.Documents))
        {
            var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
            var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
            if (root is null || model is null)
            {
                continue;
            }

            foreach (var declaration in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                if (model.GetDeclaredSymbol(declaration, cancellationToken) is IMethodSymbol { IsStatic: true } method &&
                    SymbolEqualityComparer.Default.Equals(method.ReturnType, type))
                {
                    factories.Add(method);
                    if (factories.Count >= maxResults)
                    {
                        return factories;
                    }
                }
            }
        }

        return factories;
    }

    private static Microsoft.CodeAnalysis.Text.TextSpan GetSignatureSpan(SyntaxNode syntax)
    {
        var end = syntax switch
        {
            BaseTypeDeclarationSyntax type when type.OpenBraceToken.RawKind != 0 => type.OpenBraceToken.SpanStart,
            BaseMethodDeclarationSyntax method when method.Body is not null => method.Body.OpenBraceToken.SpanStart,
            BaseMethodDeclarationSyntax method when method.ExpressionBody is not null => method.ExpressionBody.ArrowToken.SpanStart,
            PropertyDeclarationSyntax property when property.AccessorList is not null => property.AccessorList.OpenBraceToken.SpanStart,
            PropertyDeclarationSyntax property when property.ExpressionBody is not null => property.ExpressionBody.ArrowToken.SpanStart,
            IndexerDeclarationSyntax indexer when indexer.AccessorList is not null => indexer.AccessorList.OpenBraceToken.SpanStart,
            IndexerDeclarationSyntax indexer when indexer.ExpressionBody is not null => indexer.ExpressionBody.ArrowToken.SpanStart,
            AccessorDeclarationSyntax accessor when accessor.Body is not null => accessor.Body.OpenBraceToken.SpanStart,
            AccessorDeclarationSyntax accessor when accessor.ExpressionBody is not null => accessor.ExpressionBody.ArrowToken.SpanStart,
            EventDeclarationSyntax @event when @event.AccessorList is not null => @event.AccessorList.OpenBraceToken.SpanStart,
            VariableDeclaratorSyntax variable when variable.Initializer is not null => variable.Initializer.EqualsToken.SpanStart,
            _ => syntax.Span.End
        };
        return Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(syntax.SpanStart, end);
    }

    private static ISymbol? ResolveDelegateTarget(IOperation? operation)
    {
        return operation switch
        {
            IDelegateCreationOperation creation => ResolveDelegateTarget(creation.Target),
            IMethodReferenceOperation method => method.Method,
            IAnonymousFunctionOperation anonymous => anonymous.Symbol,
            IConversionOperation conversion => ResolveDelegateTarget(conversion.Operand),
            _ => null
        };
    }

    private static IEnumerable<(ISymbol Target, AttributeData Data)> FindAttributeApplications(
        AttributeSyntax attribute,
        SemanticModel model,
        CancellationToken cancellationToken)
    {
        if (attribute.Parent is not AttributeListSyntax { Parent: { } declaration } list)
        {
            yield break;
        }

        var targetKind = list.Target?.Identifier.ValueText;
        IEnumerable<ISymbol> declaredSymbols = declaration switch
        {
            BaseFieldDeclarationSyntax field => field.Declaration.Variables
                .Select(variable => model.GetDeclaredSymbol(variable, cancellationToken)).OfType<ISymbol>(),
            CompilationUnitSyntax when targetKind == "assembly" => [model.Compilation.Assembly],
            CompilationUnitSyntax when targetKind == "module" => [model.Compilation.SourceModule],
            AnonymousFunctionExpressionSyntax lambda when model.GetOperation(lambda, cancellationToken) is IAnonymousFunctionOperation function => [function.Symbol],
            _ when model.GetDeclaredSymbol(declaration, cancellationToken) is { } symbol => [symbol],
            _ => []
        };
        foreach (var declared in declaredSymbols)
        {
            var target = targetKind == "field" && declared is IPropertySymbol or IEventSymbol
                ? declared.ContainingType.GetMembers().OfType<IFieldSymbol>()
                    .FirstOrDefault(field => SymbolEqualityComparer.Default.Equals(field.AssociatedSymbol, declared))
                : declared;
            if (target is null)
            {
                continue;
            }

            var attributes = (targetKind, target) switch
            {
                ("return", IMethodSymbol method) => method.GetReturnTypeAttributes(),
                ("return", INamedTypeSymbol { DelegateInvokeMethod: { } invoke }) => invoke.GetReturnTypeAttributes(),
                _ => target.GetAttributes()
            };
            foreach (var data in attributes)
            {
                if (data.ApplicationSyntaxReference is { } syntax &&
                    syntax.SyntaxTree == attribute.SyntaxTree && syntax.Span == attribute.Span)
                {
                    yield return (target, data);
                }
            }
        }
    }

    private static bool InheritsFrom(INamedTypeSymbol type, string metadataName)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.ToDisplayString().Equals(metadataName, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static HashSet<string> ParseFilters(string? values, IReadOnlyCollection<string> allowed, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(values))
        {
            return [];
        }

        var filters = values.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => value.ToLowerInvariant())
            .ToHashSet(StringComparer.Ordinal);
        var invalid = filters.Where(value => !allowed.Contains(value, StringComparer.Ordinal)).ToArray();
        if (invalid.Length > 0)
        {
            throw new ArgumentException($"Unsupported filter values: {string.Join(", ", invalid)}.", parameterName);
        }

        return filters;
    }

    private static object DescribeParameter(IParameterSymbol parameter)
    {
        return new
        {
            parameter.Name,
            type = parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            refKind = parameter.RefKind.ToString(),
            parameter.IsOptional,
            parameter.IsParams,
            defaultValue = parameter.HasExplicitDefaultValue ? parameter.ExplicitDefaultValue?.ToString() : null
        };
    }

    private static async Task<IReadOnlyList<DiRegistration>> FindDiRegistrationsAsync(
        Solution solution,
        string? projectName,
        Func<INamedTypeSymbol?, INamedTypeSymbol?, string, bool> matchesRegistration,
        int maxResults,
        CancellationToken cancellationToken)
    {
        var results = new List<DiRegistration>();
        foreach (var project in SelectProjects(solution, projectName))
        {
            foreach (var document in project.Documents)
            {
                var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
                var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
                if (root is null || model is null)
                {
                    continue;
                }

                foreach (var syntax in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    if (model.GetOperation(syntax, cancellationToken) is not IInvocationOperation invocation ||
                        !TryClassifyDiMethod(invocation.TargetMethod, out var lifetime, out var confidence))
                    {
                        continue;
                    }

                    var (service, implementation, factoryArgument, shape) = GetDiRegistrationTypes(invocation, confidence);

                    if (!matchesRegistration(service, implementation, lifetime))
                    {
                        continue;
                    }

                    results.Add(new DiRegistration(
                        lifetime,
                        service,
                        implementation,
                        factoryArgument is null ? null : Trim(factoryArgument.Syntax.ToString(), MaximumExcerptLength),
                        invocation.TargetMethod,
                        confidence,
                        shape,
                        await CreatePositionAsync(document, syntax.GetLocation(), cancellationToken).ConfigureAwait(false)));
                    if (results.Count >= maxResults)
                    {
                        return results;
                    }
                }
            }
        }

        return results;
    }

    private static (INamedTypeSymbol? Service, INamedTypeSymbol? Implementation, IArgumentOperation? Factory, string Shape)
        GetDiRegistrationTypes(IInvocationOperation invocation, string confidence)
    {
        var typeArguments = invocation.TargetMethod.TypeArguments;
        var factory = invocation.Arguments.FirstOrDefault(argument => argument.Parameter?.Name == "implementationFactory")
            ?? invocation.Arguments.FirstOrDefault(argument => argument.Value is IAnonymousFunctionOperation or IDelegateCreationOperation);
        var instance = invocation.Arguments.FirstOrDefault(argument => argument.Parameter?.Name == "implementationInstance");
        if (typeArguments.Length >= 2)
        {
            return (typeArguments[0] as INamedTypeSymbol, typeArguments[1] as INamedTypeSymbol, factory, "two-generic");
        }

        if (typeArguments.Length == 1)
        {
            var genericService = typeArguments[0] as INamedTypeSymbol;
            if (factory is not null)
            {
                return (genericService, GetFactoryImplementationType(factory.Value), factory, "single-generic-factory");
            }

            return (genericService, instance is null ? genericService : GetConstructedImplementationType(instance.Value), null, "single-generic");
        }

        var serviceArgument = invocation.Arguments.FirstOrDefault(argument => argument.Parameter?.Name == "serviceType");
        var implementationArgument = invocation.Arguments.FirstOrDefault(argument => argument.Parameter?.Name == "implementationType");
        var service = GetTypeOfArgument(serviceArgument);
        if (implementationArgument is not null)
        {
            return (service, GetTypeOfArgument(implementationArgument), factory, "typeof-pair");
        }

        if (serviceArgument is not null)
        {
            if (factory is not null)
            {
                return (service, GetFactoryImplementationType(factory.Value), factory, "typeof-factory");
            }

            return instance is null
                ? (service, service, null, "typeof-single")
                : (service, GetConstructedImplementationType(instance.Value), null, "typeof-instance");
        }

        if (confidence == "compiler-bound-convention")
        {
            // Custom APIs without standard parameter names can still supply positional convention evidence.
            var typeOfArguments = invocation.Arguments.OrderBy(argument => argument.Parameter?.Ordinal)
                .Select(GetTypeOfArgument)
                .OfType<INamedTypeSymbol>()
                .Take(2)
                .ToArray();
            if (typeOfArguments.Length == 2)
            {
                return (typeOfArguments[0], typeOfArguments[1], factory, "typeof-pair");
            }
        }

        return (null, factory is null ? null : GetFactoryImplementationType(factory.Value), factory, "unknown");
    }

    private static INamedTypeSymbol? GetTypeOfArgument(IArgumentOperation? argument) =>
        argument is not null && UnwrapDiConversions(argument.Value) is ITypeOfOperation { TypeOperand: INamedTypeSymbol type }
            ? type
            : null;

    private static INamedTypeSymbol? GetFactoryImplementationType(IOperation value)
    {
        var operation = UnwrapDiConversions(value);
        if (operation is IDelegateCreationOperation creation)
        {
            operation = creation.Target;
        }

        if (operation is not IAnonymousFunctionOperation factory)
        {
            return null;
        }

        INamedTypeSymbol? implementation = null;
        var pending = new Stack<IOperation>(factory.Body.ChildOperations);
        while (pending.TryPop(out var child))
        {
            if (child is IReturnOperation { Kind: OperationKind.Return, ReturnedValue: { } result })
            {
                var returnedType = GetConstructedImplementationType(result);
                if (returnedType is null || implementation is not null && !SymbolEqualityComparer.Default.Equals(implementation, returnedType))
                {
                    return null;
                }

                implementation = returnedType;
            }
            else if (child is not (IAnonymousFunctionOperation or ILocalFunctionOperation))
            {
                foreach (var nested in child.ChildOperations)
                {
                    pending.Push(nested);
                }
            }
        }

        return implementation;
    }

    private static INamedTypeSymbol? GetConstructedImplementationType(IOperation value) =>
        UnwrapDiConversions(value) is IObjectCreationOperation { Type: INamedTypeSymbol type } ? type : null;

    private static IOperation UnwrapDiConversions(IOperation value)
    {
        while (value is IConversionOperation { IsImplicit: true, Conversion.IsUserDefined: false } conversion)
        {
            value = conversion.Operand;
        }

        return value;
    }

    private static bool TryClassifyDiMethod(IMethodSymbol method, out string lifetime, out string confidence)
    {
        var name = method.Name;
        lifetime = name.Contains("Singleton", StringComparison.OrdinalIgnoreCase)
            ? "singleton"
            : name.Contains("Scoped", StringComparison.OrdinalIgnoreCase)
                ? "scoped"
                : name.Contains("Transient", StringComparison.OrdinalIgnoreCase)
                    ? "transient"
                    : "unknown";
        if (lifetime == "unknown" && !name.StartsWith("TryAdd", StringComparison.Ordinal))
        {
            confidence = "none";
            return false;
        }

        var containingNamespace = method.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        confidence = containingNamespace.StartsWith("Microsoft.Extensions.DependencyInjection", StringComparison.Ordinal)
            ? "compiler-bound-framework"
            : "compiler-bound-convention";
        return true;
    }

    private sealed record DiRegistration(
        string Lifetime,
        INamedTypeSymbol? ServiceType,
        INamedTypeSymbol? ImplementationType,
        string? FactoryExpression,
        IMethodSymbol RegistrationMethod,
        string Confidence,
        string Shape,
        SourcePosition Location);

    private sealed record AttributeArgumentDescriptor(string? Name, string Expression, string? Type, string? Constant);

    private sealed record AttributeApplication(
        ISymbol Target,
        AttributeData Data,
        IReadOnlyList<AttributeArgumentDescriptor> Arguments,
        SourcePosition? Location,
        ISymbol? InheritedFrom);
}
