// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using static Microsoft.DurableTask.Analyzers.Orchestration.ContinueAsNewOrchestrationAnalyzer;

namespace Microsoft.DurableTask.Analyzers.Orchestration;

/// <summary>
/// Reports potentially unbounded while, do and for loops that schedule durable
/// operations without calling <c>ContinueAsNew</c>.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ContinueAsNewOrchestrationAnalyzer : OrchestrationAnalyzer<ContinueAsNewOrchestrationVisitor>
{
    /// <summary>
    /// Diagnostic ID supported for the analyzer.
    /// </summary>
    public const string DiagnosticId = "DURABLE0011";

    static readonly LocalizableString Title = new LocalizableResourceString(nameof(Resources.ContinueAsNewOrchestrationAnalyzerTitle), Resources.ResourceManager, typeof(Resources));
    static readonly LocalizableString MessageFormat = new LocalizableResourceString(nameof(Resources.ContinueAsNewOrchestrationAnalyzerMessageFormat), Resources.ResourceManager, typeof(Resources));

    static readonly DiagnosticDescriptor Rule = new(
        DiagnosticId,
        Title,
        MessageFormat,
        AnalyzersCategories.Orchestration,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: "https://aka.ms/durabletask-analyzers");

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Rule];

    /// <summary>
    /// Inspects orchestration entry points and the helpers they execute.
    /// </summary>
    public sealed class ContinueAsNewOrchestrationVisitor : MethodProbeOrchestrationVisitor
    {
        readonly ConcurrentDictionary<Location, byte> reportedLocations = new();

        /// <inheritdoc/>
        public override bool Initialize() => this.KnownTypeSymbols.TaskOrchestrationContext is not null;

        /// <inheritdoc/>
        public override void VisitDurableFunction(SemanticModel semanticModel, MethodDeclarationSyntax methodSyntax, IMethodSymbol methodSymbol, string orchestrationName, Action<Diagnostic> reportDiagnostic)
            => this.VisitMethod(semanticModel, methodSyntax, methodSymbol, orchestrationName, reportDiagnostic);

        /// <inheritdoc/>
        public override void VisitTaskOrchestrator(SemanticModel semanticModel, MethodDeclarationSyntax methodSyntax, IMethodSymbol methodSymbol, string orchestrationName, Action<Diagnostic> reportDiagnostic)
        {
            // An inherited RunAsync may call an overridden helper.
            // Visit overrides directly because the call walker only sees
            // the base method at the call site.
            if (methodSyntax.Identifier.ValueText == "RunAsync" || methodSymbol.IsOverride)
            {
                this.VisitMethod(semanticModel, methodSyntax, methodSymbol, orchestrationName, reportDiagnostic);
            }
        }

        /// <inheritdoc/>
        public override void VisitFuncOrchestrator(SemanticModel semanticModel, SyntaxNode methodSyntax, IMethodSymbol methodSymbol, string orchestrationName, Action<Diagnostic> reportDiagnostic)
            => this.VisitMethod(semanticModel, methodSyntax, methodSymbol, orchestrationName, reportDiagnostic);

        /// <inheritdoc/>
        protected override void VisitMethod(SemanticModel semanticModel, SyntaxNode methodSyntax, IMethodSymbol methodSymbol, string orchestrationName, Action<Diagnostic> reportDiagnostic)
        {
            if (semanticModel.SyntaxTree != methodSyntax.SyntaxTree)
            {
                if (!this.Compilation.ContainsSyntaxTree(methodSyntax.SyntaxTree))
                {
                    return;
                }

                semanticModel = this.Compilation.GetSemanticModel(methodSyntax.SyntaxTree);
            }

            DurableCallInspector inspector = new(this.Compilation, this.KnownTypeSymbols, location =>
            {
                if (this.reportedLocations.TryAdd(location, 0))
                {
                    reportDiagnostic(Diagnostic.Create(Rule, location, orchestrationName));
                }
            });
            inspector.Visit(semanticModel.GetOperation(methodSyntax) switch
            {
                IAnonymousFunctionOperation lambda => lambda.Body,
                ILocalFunctionOperation local => local.Body,
                IOperation root => root,
                null => null,
            });
        }
    }
}
