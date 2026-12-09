// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using static Microsoft.DurableTask.Analyzers.Orchestration.ContinueAsNewOrchestrationAnalyzer;

namespace Microsoft.DurableTask.Analyzers.Orchestration;

/// <summary>
/// Analyzer that reports a warning when an orchestration contains an unbounded loop
/// (<c>while</c>, <c>do-while</c>, or <c>for</c>) that calls history-growing
/// <c>TaskOrchestrationContext</c> methods (directly or via helper methods) without calling
/// <c>ContinueAsNew</c> within that loop.
/// Every orchestration API call adds to the replay history, so unbounded loops without
/// <c>ContinueAsNew</c> lead to unbounded history growth.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ContinueAsNewOrchestrationAnalyzer : OrchestrationAnalyzer<ContinueAsNewOrchestrationVisitor>
{
    /// <summary>
    /// Diagnostic ID supported for the analyzer.
    /// </summary>
    public const string DiagnosticId = "DURABLE0011";

    const long MaxBoundedLoopConstant = 1000;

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
    /// Visitor that inspects orchestration methods for unbounded loops without <c>ContinueAsNew</c>,
    /// including <c>while</c>, <c>do-while</c>, and <c>for</c> loops as well as helper methods
    /// invoked from within the loop body.
    /// </summary>
    public sealed class ContinueAsNewOrchestrationVisitor : MethodProbeOrchestrationVisitor
    {
        /// <inheritdoc/>
        public override bool Initialize()
        {
            return this.KnownTypeSymbols.TaskOrchestrationContext is not null;
        }

        /// <inheritdoc/>
        protected override void VisitMethod(SemanticModel semanticModel, SyntaxNode methodSyntax, IMethodSymbol methodSymbol, string orchestrationName, Action<Diagnostic> reportDiagnostic)
        {
            foreach (SyntaxNode node in methodSyntax.DescendantNodes())
            {
                switch (node)
                {
                    case WhileStatementSyntax whileStatement:
                        this.AnalyzeWhileStatement(semanticModel, whileStatement, orchestrationName, reportDiagnostic);
                        break;

                    case DoStatementSyntax doStatement:
                        this.AnalyzeDoStatement(semanticModel, doStatement, orchestrationName, reportDiagnostic);
                        break;

                    case ForStatementSyntax forStatement:
                        this.AnalyzeForStatement(semanticModel, forStatement, orchestrationName, reportDiagnostic);
                        break;
                }
            }
        }

        static bool IsConstantFalse(IOperation? condition)
        {
            return condition?.ConstantValue is { HasValue: true, Value: false };
        }

        static bool IsBoundedByCompileTimeConstantCounter(
            SemanticModel semanticModel,
            IOperation? condition,
            IOperation loopBody,
            ImmutableArray<IOperation> atLoopBottom)
        {
            if (condition is null)
            {
                return false;
            }

            IOperation unwrappedCondition = Unwrap(condition);
            if (unwrappedCondition is not IBinaryOperation binaryOp)
            {
                return false;
            }

            if (binaryOp.OperatorKind is not (
                BinaryOperatorKind.LessThan or
                BinaryOperatorKind.LessThanOrEqual or
                BinaryOperatorKind.GreaterThan or
                BinaryOperatorKind.GreaterThanOrEqual or
                BinaryOperatorKind.NotEquals))
            {
                return false;
            }

            IOperation left = Unwrap(binaryOp.LeftOperand);
            IOperation right = Unwrap(binaryOp.RightOperand);

            if (left is ILocalReferenceOperation leftLocal &&
                IsBoundedConstantExpression(semanticModel, right, loopBody) &&
                IsCounterSteppedInLoop(leftLocal.Local, loopBody, atLoopBottom))
            {
                return true;
            }

            if (right is ILocalReferenceOperation rightLocal &&
                IsBoundedConstantExpression(semanticModel, left, loopBody) &&
                IsCounterSteppedInLoop(rightLocal.Local, loopBody, atLoopBottom))
            {
                return true;
            }

            return false;
        }

        static bool IsBoundedConstantExpression(SemanticModel semanticModel, IOperation operand, IOperation loopBody)
        {
            if (TryGetBoundedIntegralConstant(operand.ConstantValue))
            {
                return true;
            }

            if (operand is ILocalReferenceOperation localRef &&
                !IsLocalAssignedInOperation(localRef.Local, loopBody))
            {
                foreach (SyntaxReference syntaxRef in localRef.Local.DeclaringSyntaxReferences)
                {
                    if (syntaxRef.GetSyntax() is VariableDeclaratorSyntax { Initializer.Value: ExpressionSyntax initExpr } &&
                        syntaxRef.SyntaxTree == semanticModel.SyntaxTree &&
                        TryGetBoundedIntegralConstant(semanticModel.GetConstantValue(initExpr)))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        static bool TryGetBoundedIntegralConstant(Optional<object?> constantValue)
        {
            if (!constantValue.HasValue || constantValue.Value is null)
            {
                return false;
            }

            long numericValue;
            switch (constantValue.Value)
            {
                case int i:
                    numericValue = i;
                    break;
                case long l:
                    numericValue = l;
                    break;
                case short s:
                    numericValue = s;
                    break;
                case byte b:
                    numericValue = b;
                    break;
                case sbyte sb:
                    numericValue = sb;
                    break;
                case uint ui:
                    numericValue = ui;
                    break;
                case ushort us:
                    numericValue = us;
                    break;
                case ulong ul when ul <= MaxBoundedLoopConstant:
                    numericValue = (long)ul;
                    break;
                default:
                    return false;
            }

            return numericValue >= -MaxBoundedLoopConstant && numericValue <= MaxBoundedLoopConstant;
        }

        static bool IsCounterSteppedInLoop(ILocalSymbol counter, IOperation loopBody, ImmutableArray<IOperation> atLoopBottom)
        {
            foreach (IOperation bottomOp in atLoopBottom)
            {
                if (ContainsCounterStep(counter, bottomOp))
                {
                    return true;
                }
            }

            return ContainsCounterStep(counter, loopBody);
        }

        static bool ContainsCounterStep(ILocalSymbol counter, IOperation root)
        {
            foreach (IOperation op in EnumerateSelfAndDescendants(root))
            {
                switch (op)
                {
                    case IIncrementOrDecrementOperation incDec
                        when Unwrap(incDec.Target) is ILocalReferenceOperation targetLocal &&
                             SymbolEqualityComparer.Default.Equals(targetLocal.Local, counter):
                        return true;

                    case ICompoundAssignmentOperation compound
                        when (compound.OperatorKind is BinaryOperatorKind.Add or BinaryOperatorKind.Subtract) &&
                             Unwrap(compound.Target) is ILocalReferenceOperation targetLocal &&
                             SymbolEqualityComparer.Default.Equals(targetLocal.Local, counter) &&
                             TryGetBoundedIntegralConstant(compound.Value.ConstantValue):
                        return true;

                    case ISimpleAssignmentOperation assign
                        when Unwrap(assign.Target) is ILocalReferenceOperation targetLocal &&
                             SymbolEqualityComparer.Default.Equals(targetLocal.Local, counter) &&
                             Unwrap(assign.Value) is IBinaryOperation bin &&
                             (bin.OperatorKind is BinaryOperatorKind.Add or BinaryOperatorKind.Subtract):
                        return true;
                }
            }

            return false;
        }

        static bool IsLocalAssignedInOperation(ILocalSymbol local, IOperation root)
        {
            foreach (IOperation op in EnumerateSelfAndDescendants(root))
            {
                switch (op)
                {
                    case IIncrementOrDecrementOperation incDec
                        when Unwrap(incDec.Target) is ILocalReferenceOperation targetLocal &&
                             SymbolEqualityComparer.Default.Equals(targetLocal.Local, local):
                        return true;

                    case IAssignmentOperation assign
                        when Unwrap(assign.Target) is ILocalReferenceOperation targetLocal &&
                             SymbolEqualityComparer.Default.Equals(targetLocal.Local, local):
                        return true;
                }
            }

            return false;
        }

        static IEnumerable<IOperation> EnumerateSelfAndDescendants(IOperation root)
        {
            yield return root;
            foreach (IOperation descendant in root.Descendants())
            {
                yield return descendant;
            }
        }

        static IOperation Unwrap(IOperation operation)
        {
            IOperation current = operation;
            while (true)
            {
                switch (current)
                {
                    case IConversionOperation conv:
                        current = conv.Operand;
                        break;
                    case IParenthesizedOperation paren:
                        current = paren.Operand;
                        break;
                    default:
                        return current;
                }
            }
        }

        void AnalyzeWhileStatement(SemanticModel semanticModel, WhileStatementSyntax whileStatement, string orchestrationName, Action<Diagnostic> reportDiagnostic)
        {
            if (semanticModel.GetOperation(whileStatement) is not IWhileLoopOperation whileLoop || whileLoop.Body is null)
            {
                return;
            }

            if (IsConstantFalse(whileLoop.Condition) ||
                IsBoundedByCompileTimeConstantCounter(semanticModel, whileLoop.Condition, whileLoop.Body, ImmutableArray<IOperation>.Empty))
            {
                return;
            }

            if (this.HasUnboundedHistoryGrowth(semanticModel, whileLoop.Body))
            {
                reportDiagnostic(Diagnostic.Create(Rule, whileStatement.WhileKeyword.GetLocation(), orchestrationName));
            }
        }

        void AnalyzeDoStatement(SemanticModel semanticModel, DoStatementSyntax doStatement, string orchestrationName, Action<Diagnostic> reportDiagnostic)
        {
            if (semanticModel.GetOperation(doStatement) is not IWhileLoopOperation doLoop || doLoop.Body is null)
            {
                return;
            }

            if (IsConstantFalse(doLoop.Condition) ||
                IsBoundedByCompileTimeConstantCounter(semanticModel, doLoop.Condition, doLoop.Body, ImmutableArray<IOperation>.Empty))
            {
                return;
            }

            if (this.HasUnboundedHistoryGrowth(semanticModel, doLoop.Body))
            {
                reportDiagnostic(Diagnostic.Create(Rule, doStatement.DoKeyword.GetLocation(), orchestrationName));
            }
        }

        void AnalyzeForStatement(SemanticModel semanticModel, ForStatementSyntax forStatement, string orchestrationName, Action<Diagnostic> reportDiagnostic)
        {
            if (semanticModel.GetOperation(forStatement) is not IForLoopOperation forLoop || forLoop.Body is null)
            {
                return;
            }

            if (IsConstantFalse(forLoop.Condition) ||
                IsBoundedByCompileTimeConstantCounter(semanticModel, forLoop.Condition, forLoop.Body, forLoop.AtLoopBottom))
            {
                return;
            }

            if (this.HasUnboundedHistoryGrowth(semanticModel, forLoop.Body))
            {
                reportDiagnostic(Diagnostic.Create(Rule, forStatement.ForKeyword.GetLocation(), orchestrationName));
            }
        }

        bool HasUnboundedHistoryGrowth(SemanticModel semanticModel, IOperation loopBody)
        {
            bool hasHistoryGrowingCall = false;
            bool hasContinueAsNew = false;
            HashSet<IMethodSymbol> visitedMethods = new(SymbolEqualityComparer.Default);

            this.InspectOperationTree(semanticModel, loopBody, visitedMethods, ref hasHistoryGrowingCall, ref hasContinueAsNew);

            return hasHistoryGrowingCall && !hasContinueAsNew;
        }

        void InspectOperationTree(
            SemanticModel semanticModel,
            IOperation rootOperation,
            HashSet<IMethodSymbol> visitedMethods,
            ref bool hasHistoryGrowingCall,
            ref bool hasContinueAsNew)
        {
            foreach (IOperation child in rootOperation.ChildOperations)
            {
                // Declarations of lambdas or local functions inside a loop are not executed unless invoked.
                if (child is IAnonymousFunctionOperation or ILocalFunctionOperation)
                {
                    continue;
                }

                if (child is IInvocationOperation invocation)
                {
                    this.InspectInvocation(semanticModel, invocation, visitedMethods, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                }

                if (hasHistoryGrowingCall && hasContinueAsNew)
                {
                    return;
                }

                this.InspectOperationTree(semanticModel, child, visitedMethods, ref hasHistoryGrowingCall, ref hasContinueAsNew);

                if (hasHistoryGrowingCall && hasContinueAsNew)
                {
                    return;
                }
            }
        }

        void InspectInvocation(
            SemanticModel semanticModel,
            IInvocationOperation invocation,
            HashSet<IMethodSymbol> visitedMethods,
            ref bool hasHistoryGrowingCall,
            ref bool hasContinueAsNew)
        {
            IMethodSymbol targetMethod = invocation.TargetMethod;

            if (targetMethod.IsEqualTo(this.KnownTypeSymbols.TaskOrchestrationContext, "ContinueAsNew"))
            {
                hasContinueAsNew = true;
                return;
            }

            if (this.IsHistoryGrowingContextMethod(targetMethod))
            {
                hasHistoryGrowingCall = true;
                return;
            }

            IMethodSymbol methodDefinition = targetMethod.OriginalDefinition;
            if (!visitedMethods.Add(methodDefinition))
            {
                return;
            }

            foreach (SyntaxReference syntaxRef in methodDefinition.DeclaringSyntaxReferences)
            {
                SyntaxNode syntax = syntaxRef.GetSyntax();
                if (syntax is not (MethodDeclarationSyntax or LocalFunctionStatementSyntax))
                {
                    continue;
                }

                if (!this.Compilation.ContainsSyntaxTree(syntax.SyntaxTree))
                {
                    continue;
                }

                SemanticModel calleeModel = semanticModel.SyntaxTree == syntax.SyntaxTree
                    ? semanticModel
                    : this.Compilation.GetSemanticModel(syntax.SyntaxTree);

                IOperation? calleeOperation = calleeModel.GetOperation(syntax);
                if (calleeOperation is not null)
                {
                    this.InspectOperationTree(calleeModel, calleeOperation, visitedMethods, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                }

                if (hasHistoryGrowingCall && hasContinueAsNew)
                {
                    return;
                }
            }
        }

        bool IsHistoryGrowingContextMethod(IMethodSymbol targetMethod)
        {
            bool isContextMethod =
                SymbolEqualityComparer.Default.Equals(targetMethod.ContainingType, this.KnownTypeSymbols.TaskOrchestrationContext) ||
                SymbolEqualityComparer.Default.Equals(targetMethod.ContainingType?.OriginalDefinition, this.KnownTypeSymbols.TaskOrchestrationContext);

            if (!isContextMethod)
            {
                return false;
            }

            return targetMethod.Name is not (
                "ContinueAsNew" or
                "CreateReplaySafeLogger" or
                "GetInput" or
                "NewGuid" or
                "SetCustomStatus" or
                "CompareVersionTo");
        }
    }
}
