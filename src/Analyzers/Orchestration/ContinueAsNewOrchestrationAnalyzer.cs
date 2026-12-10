// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Linq;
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
            ILoopOperation loopOperation)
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

            if (binaryOp.OperatorKind == BinaryOperatorKind.ConditionalAnd)
            {
                return IsBoundedByCompileTimeConstantCounter(semanticModel, binaryOp.LeftOperand, loopOperation) ||
                    IsBoundedByCompileTimeConstantCounter(semanticModel, binaryOp.RightOperand, loopOperation);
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
                TryGetBoundedConstantExpressionValue(semanticModel, right, loopOperation, out long rightBound) &&
                IsBoundedCounterProgression(semanticModel, leftLocal.Local, binaryOp.OperatorKind, rightBound, loopOperation))
            {
                return true;
            }

            if (right is ILocalReferenceOperation rightLocal &&
                TryGetBoundedConstantExpressionValue(semanticModel, left, loopOperation, out long leftBound) &&
                IsBoundedCounterProgression(semanticModel, rightLocal.Local, FlipComparisonOperator(binaryOp.OperatorKind), leftBound, loopOperation))
            {
                return true;
            }

            return false;
        }

        static BinaryOperatorKind FlipComparisonOperator(BinaryOperatorKind operatorKind)
        {
            return operatorKind switch
            {
                BinaryOperatorKind.LessThan => BinaryOperatorKind.GreaterThan,
                BinaryOperatorKind.LessThanOrEqual => BinaryOperatorKind.GreaterThanOrEqual,
                BinaryOperatorKind.GreaterThan => BinaryOperatorKind.LessThan,
                BinaryOperatorKind.GreaterThanOrEqual => BinaryOperatorKind.LessThanOrEqual,
                _ => operatorKind,
            };
        }

        static bool TryGetBoundedConstantExpressionValue(
            SemanticModel semanticModel,
            IOperation operand,
            ILoopOperation loopOperation,
            out long value)
        {
            if (TryGetBoundedIntegralConstant(operand.ConstantValue, out value))
            {
                return true;
            }

            IOperation rootOperation = GetRootOperation(loopOperation);
            if (operand is ILocalReferenceOperation localRef &&
                !IsLocalModifiedInOperation(localRef.Local, rootOperation) &&
                TryGetLocalInitializerConstant(semanticModel, localRef.Local, out value))
            {
                return true;
            }

            value = 0;
            return false;
        }

        static bool TryGetLocalInitializerConstant(SemanticModel semanticModel, ILocalSymbol local, out long value)
        {
            foreach (VariableDeclaratorSyntax declarator in local.DeclaringSyntaxReferences
                .Select(syntaxRef => syntaxRef.GetSyntax())
                .OfType<VariableDeclaratorSyntax>()
                .Where(declarator => declarator.Initializer?.Value is not null && declarator.SyntaxTree == semanticModel.SyntaxTree))
            {
                if (TryGetBoundedIntegralConstant(semanticModel.GetConstantValue(declarator.Initializer!.Value), out value))
                {
                    return true;
                }
            }

            value = 0;
            return false;
        }

        static bool TryGetBoundedIntegralConstant(Optional<object?> constantValue, out long numericValue)
        {
            numericValue = 0;
            if (!constantValue.HasValue || constantValue.Value is null)
            {
                return false;
            }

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

        static bool IsBoundedCounterProgression(
            SemanticModel semanticModel,
            ILocalSymbol counter,
            BinaryOperatorKind comparisonOperator,
            long boundValue,
            ILoopOperation loopOperation)
        {
            if (!TryGetIntegralTypeRange(counter.Type, out long typeMin, out long typeMax))
            {
                return false;
            }

            if (!TryGetCounterInitialValue(semanticModel, counter, loopOperation, out long initialValue) ||
                initialValue < typeMin ||
                initialValue > typeMax)
            {
                return false;
            }

            if (!TryGetValidatedLoopCounterStep(counter, loopOperation, out long stepDelta))
            {
                return false;
            }

            bool isDoWhile = loopOperation is IWhileLoopOperation { ConditionIsTop: false };
            return EstablishIterationBound(initialValue, comparisonOperator, boundValue, stepDelta, isDoWhile, typeMin, typeMax);
        }

        static bool TryGetIntegralTypeRange(ITypeSymbol? type, out long typeMin, out long typeMax)
        {
            switch (type?.SpecialType)
            {
                case SpecialType.System_SByte:
                    typeMin = sbyte.MinValue;
                    typeMax = sbyte.MaxValue;
                    return true;
                case SpecialType.System_Byte:
                    typeMin = byte.MinValue;
                    typeMax = byte.MaxValue;
                    return true;
                case SpecialType.System_Int16:
                    typeMin = short.MinValue;
                    typeMax = short.MaxValue;
                    return true;
                case SpecialType.System_UInt16:
                    typeMin = ushort.MinValue;
                    typeMax = ushort.MaxValue;
                    return true;
                case SpecialType.System_Int32:
                    typeMin = int.MinValue;
                    typeMax = int.MaxValue;
                    return true;
                case SpecialType.System_UInt32:
                    typeMin = uint.MinValue;
                    typeMax = uint.MaxValue;
                    return true;
                case SpecialType.System_Int64:
                    typeMin = long.MinValue;
                    typeMax = long.MaxValue;
                    return true;
                case SpecialType.System_UInt64:
                    typeMin = 0;
                    typeMax = long.MaxValue;
                    return true;
                default:
                    typeMin = 0;
                    typeMax = 0;
                    return false;
            }
        }

        static bool TryGetCounterInitialValue(
            SemanticModel semanticModel,
            ILocalSymbol counter,
            ILoopOperation loopOperation,
            out long initialValue)
        {
            if (loopOperation is IForLoopOperation forLoop &&
                TryGetForInitializerConstant(counter, forLoop.Before, out initialValue))
            {
                return true;
            }

            if (!TryGetLocalInitializerConstant(semanticModel, counter, out initialValue))
            {
                return false;
            }

            // Ensure the counter is not declared outside an enclosing outer loop where it could persist across outer iterations.
            for (IOperation? parent = loopOperation.Parent; parent is not null; parent = parent.Parent)
            {
                if (parent is ILoopOperation outerLoop &&
                    !counter.DeclaringSyntaxReferences.All(r => outerLoop.Syntax.Span.Contains(r.Span)))
                {
                    return false;
                }
            }

            // Ensure the counter is never modified anywhere outside the loop itself.
            IOperation rootOperation = GetRootOperation(loopOperation);
            foreach (IOperation op in EnumerateSelfAndDescendants(rootOperation))
            {
                if (IsInsideOperation(op, loopOperation))
                {
                    continue;
                }

                if (IsDirectModificationOfLocal(op, counter))
                {
                    return false;
                }
            }

            return true;
        }

        static bool TryGetForInitializerConstant(
            ILocalSymbol counter,
            ImmutableArray<IOperation> beforeOperations,
            out long initialValue)
        {
            initialValue = 0;
            bool foundInitializer = false;

            foreach (IOperation beforeOp in beforeOperations)
            {
                foreach (IOperation op in EnumerateSelfAndDescendants(beforeOp))
                {
                    if (op is IVariableDeclaratorOperation declarator &&
                        SymbolEqualityComparer.Default.Equals(declarator.Symbol, counter))
                    {
                        IOperation? initValue = declarator.Initializer?.Value ??
                            (declarator.Parent is IVariableDeclarationOperation { Initializer.Value: IOperation parentInit } ? parentInit : null);
                        if (initValue is null || !TryGetBoundedIntegralConstant(Unwrap(initValue).ConstantValue, out initialValue))
                        {
                            return false;
                        }

                        foundInitializer = true;
                    }
                    else if (op is ISimpleAssignmentOperation assign &&
                             IsLocalReference(assign.Target, counter))
                    {
                        if (!TryGetBoundedIntegralConstant(Unwrap(assign.Value).ConstantValue, out initialValue))
                        {
                            return false;
                        }

                        foundInitializer = true;
                    }
                    else if (IsDirectModificationOfLocal(op, counter))
                    {
                        return false;
                    }
                }
            }

            return foundInitializer;
        }

        static bool TryGetValidatedLoopCounterStep(
            ILocalSymbol counter,
            ILoopOperation loopOperation,
            out long stepDelta)
        {
            stepDelta = 0;

            IOperation? condition = loopOperation switch
            {
                IWhileLoopOperation whileLoop => whileLoop.Condition,
                IForLoopOperation forLoop => forLoop.Condition,
                _ => null,
            };

            if (condition is not null && IsLocalModifiedInOperation(counter, condition))
            {
                return false;
            }

            List<long> deltas = [];
            bool hasUnconditionalStep = false;

            if (loopOperation is IForLoopOperation forLoopWithBottom)
            {
                foreach (IOperation bottomOp in forLoopWithBottom.AtLoopBottom)
                {
                    if (!ValidateCounterModificationsInSubtree(counter, bottomOp, deltas))
                    {
                        return false;
                    }

                    if (IsUnconditionalStepStatement(bottomOp, counter))
                    {
                        hasUnconditionalStep = true;
                    }
                }
            }

            if (loopOperation.Body is not null)
            {
                if (!ValidateCounterModificationsInSubtree(counter, loopOperation.Body, deltas))
                {
                    return false;
                }

                if (HasUnconditionalStepInBody(loopOperation.Body, counter))
                {
                    hasUnconditionalStep = true;
                }
            }

            if (!hasUnconditionalStep || deltas.Count != 1)
            {
                return false;
            }

            stepDelta = deltas[0];
            return true;
        }

        static bool ValidateCounterModificationsInSubtree(
            ILocalSymbol counter,
            IOperation root,
            List<long> deltas)
        {
            foreach (IOperation op in EnumerateSelfAndDescendants(root))
            {
                if (!IsDirectModificationOfLocal(op, counter))
                {
                    continue;
                }

                if (!TryGetCounterStepDelta(op, counter, out long delta))
                {
                    return false;
                }

                deltas.Add(delta);
            }

            return true;
        }

        static bool HasUnconditionalStepInBody(IOperation loopBody, ILocalSymbol counter)
        {
            if (loopBody is IBlockOperation block)
            {
                foreach (IOperation statement in block.Operations)
                {
                    if (IsUnconditionalStepStatement(statement, counter))
                    {
                        return true;
                    }

                    if (ContainsLoopRepeatingBranch(statement))
                    {
                        return false;
                    }
                }

                return false;
            }

            return IsUnconditionalStepStatement(loopBody, counter);
        }

        static bool IsUnconditionalStepStatement(IOperation statement, ILocalSymbol counter)
        {
            IOperation unwrapped = statement is IExpressionStatementOperation exprStmt
                ? Unwrap(exprStmt.Operation)
                : Unwrap(statement);

            return TryGetCounterStepDelta(unwrapped, counter, out _);
        }

        static bool ContainsLoopRepeatingBranch(IOperation statement)
        {
            return EnumerateSelfAndDescendants(statement)
                .Any(op => op is IBranchOperation { BranchKind: BranchKind.Continue or BranchKind.GoTo } or ILabeledOperation);
        }

        static bool TryGetCounterStepDelta(IOperation op, ILocalSymbol counter, out long delta)
        {
            delta = 0;

            switch (op)
            {
                case IIncrementOrDecrementOperation incDec when IsLocalReference(incDec.Target, counter):
                    delta = incDec.Kind == OperationKind.Increment ? 1 : -1;
                    return true;

                case ICompoundAssignmentOperation compound
                    when (compound.OperatorKind is BinaryOperatorKind.Add or BinaryOperatorKind.Subtract) &&
                         IsLocalReference(compound.Target, counter) &&
                         TryGetBoundedIntegralConstant(Unwrap(compound.Value).ConstantValue, out long compoundConst) &&
                         compoundConst != 0:
                    delta = compound.OperatorKind == BinaryOperatorKind.Add ? compoundConst : -compoundConst;
                    return true;

                case ISimpleAssignmentOperation assign
                    when IsLocalReference(assign.Target, counter) &&
                         Unwrap(assign.Value) is IBinaryOperation bin &&
                         (bin.OperatorKind is BinaryOperatorKind.Add or BinaryOperatorKind.Subtract):
                    if (IsLocalReference(bin.LeftOperand, counter) &&
                        TryGetBoundedIntegralConstant(Unwrap(bin.RightOperand).ConstantValue, out long rightConst) &&
                        rightConst != 0)
                    {
                        delta = bin.OperatorKind == BinaryOperatorKind.Add ? rightConst : -rightConst;
                        return true;
                    }

                    if (bin.OperatorKind == BinaryOperatorKind.Add &&
                        IsLocalReference(bin.RightOperand, counter) &&
                        TryGetBoundedIntegralConstant(Unwrap(bin.LeftOperand).ConstantValue, out long leftConst) &&
                        leftConst != 0)
                    {
                        delta = leftConst;
                        return true;
                    }

                    return false;

                default:
                    return false;
            }
        }

        static bool EstablishIterationBound(
            long initialValue,
            BinaryOperatorKind comparisonOperator,
            long boundValue,
            long stepDelta,
            bool isDoWhile,
            long typeMin,
            long typeMax)
        {
            if (stepDelta == 0)
            {
                return false;
            }

            long iterations;
            switch (comparisonOperator)
            {
                case BinaryOperatorKind.LessThan:
                    if (stepDelta <= 0)
                    {
                        return false;
                    }

                    iterations = initialValue >= boundValue
                        ? (isDoWhile ? 1 : 0)
                        : ((boundValue - initialValue - 1) / stepDelta) + 1;
                    break;

                case BinaryOperatorKind.LessThanOrEqual:
                    if (stepDelta <= 0)
                    {
                        return false;
                    }

                    iterations = initialValue > boundValue
                        ? (isDoWhile ? 1 : 0)
                        : ((boundValue - initialValue) / stepDelta) + 1;
                    break;

                case BinaryOperatorKind.GreaterThan:
                    if (stepDelta >= 0)
                    {
                        return false;
                    }

                    iterations = initialValue <= boundValue
                        ? (isDoWhile ? 1 : 0)
                        : ((initialValue - boundValue - 1) / (-stepDelta)) + 1;
                    break;

                case BinaryOperatorKind.GreaterThanOrEqual:
                    if (stepDelta >= 0)
                    {
                        return false;
                    }

                    iterations = initialValue < boundValue
                        ? (isDoWhile ? 1 : 0)
                        : ((initialValue - boundValue) / (-stepDelta)) + 1;
                    break;

                case BinaryOperatorKind.NotEquals:
                    if (initialValue == boundValue)
                    {
                        if (isDoWhile)
                        {
                            return false;
                        }

                        iterations = 0;
                        break;
                    }

                    if (boundValue > initialValue)
                    {
                        if (stepDelta <= 0)
                        {
                            return false;
                        }

                        long distance = boundValue - initialValue;
                        if (distance % stepDelta != 0)
                        {
                            return false;
                        }

                        iterations = distance / stepDelta;
                    }
                    else
                    {
                        if (stepDelta >= 0)
                        {
                            return false;
                        }

                        long absStep = -stepDelta;
                        long distance = initialValue - boundValue;
                        if (distance % absStep != 0)
                        {
                            return false;
                        }

                        iterations = distance / absStep;
                    }

                    break;

                default:
                    return false;
            }

            if (iterations < 0 || iterations > MaxBoundedLoopConstant)
            {
                return false;
            }

            long terminalValue = initialValue + (iterations * stepDelta);
            return terminalValue >= typeMin && terminalValue <= typeMax;
        }

        static bool IsLocalModifiedInOperation(ILocalSymbol local, IOperation root)
        {
            foreach (IOperation op in EnumerateSelfAndDescendants(root))
            {
                if (IsDirectModificationOfLocal(op, local))
                {
                    return true;
                }
            }

            return false;
        }

        static bool IsDirectModificationOfLocal(IOperation op, ILocalSymbol local)
        {
            switch (op)
            {
                case IIncrementOrDecrementOperation incDec when IsLocalReference(incDec.Target, local):
                    return true;

                case IAssignmentOperation assign when IsLocalModifiedByAssignmentTarget(assign.Target, local):
                    return true;

                case IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } arg
                    when IsLocalReference(arg.Value, local):
                    return true;

                case IAddressOfOperation addr when IsLocalReference(addr.Reference, local):
                    return true;

                default:
                    return false;
            }
        }

        static bool IsLocalModifiedByAssignmentTarget(IOperation target, ILocalSymbol local)
        {
            IOperation unwrapped = Unwrap(target);
            if (IsLocalReference(unwrapped, local))
            {
                return true;
            }

            if (unwrapped is ITupleOperation tupleOp)
            {
                foreach (IOperation element in tupleOp.Elements)
                {
                    if (IsLocalModifiedByAssignmentTarget(element, local))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        static bool IsLocalReference(IOperation operation, ILocalSymbol local)
        {
            return Unwrap(operation) is ILocalReferenceOperation localRef &&
                SymbolEqualityComparer.Default.Equals(localRef.Local, local);
        }

        static bool ReferencesParameter(IOperation operation, IParameterSymbol parameter)
        {
            return UnwrapDelegate(operation) is IParameterReferenceOperation paramRef &&
                SymbolEqualityComparer.Default.Equals(paramRef.Parameter.OriginalDefinition, parameter);
        }

        static bool CanDefinitionReachInvocation(
            IOperation definitionOp,
            IOperation invocationOp,
            ILocalSymbol delegateLocal)
        {
            if (IsInsideOperation(invocationOp, definitionOp))
            {
                return false;
            }

            if (definitionOp.Syntax.SpanStart > invocationOp.Syntax.SpanStart &&
                !SharesEnclosingLoop(definitionOp, invocationOp))
            {
                return false;
            }

            for (IOperation? current = invocationOp.Parent; current is not null; current = current.Parent)
            {
                if (current is not IBlockOperation block || ContainsLabel(block))
                {
                    continue;
                }

                int invocationStmtIndex = FindContainingStatementIndex(block, invocationOp);
                if (invocationStmtIndex < 0)
                {
                    continue;
                }

                int defStmtIndex = FindContainingStatementIndex(block, definitionOp);
                int startCheckIndex = defStmtIndex >= 0 && defStmtIndex < invocationStmtIndex
                    ? defStmtIndex + 1
                    : 0;

                for (int j = startCheckIndex; j < invocationStmtIndex; j++)
                {
                    if (IsOverwritingSimpleAssignmentToLocal(block.Operations[j], delegateLocal))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        static int FindContainingStatementIndex(IBlockOperation block, IOperation target)
        {
            for (int i = 0; i < block.Operations.Length; i++)
            {
                if (IsInsideOperation(target, block.Operations[i]))
                {
                    return i;
                }
            }

            return -1;
        }

        static bool SharesEnclosingLoop(IOperation first, IOperation second)
        {
            for (IOperation? current = second.Parent; current is not null; current = current.Parent)
            {
                if (current is ILoopOperation loop && IsInsideOperation(first, loop))
                {
                    return true;
                }
            }

            return false;
        }

        static bool IsOverwritingSimpleAssignmentToLocal(IOperation statement, ILocalSymbol local)
        {
            return statement switch
            {
                IExpressionStatementOperation exprStmt =>
                    Unwrap(exprStmt.Operation) is ISimpleAssignmentOperation assign &&
                    IsLocalReference(assign.Target, local) &&
                    !ReferencesLocal(assign.Value, local),
                IBlockOperation nestedBlock =>
                    !ContainsLabel(nestedBlock) &&
                    nestedBlock.Operations.Any(op => IsOverwritingSimpleAssignmentToLocal(op, local)),
                _ => false,
            };
        }

        static bool ReferencesLocal(IOperation root, ILocalSymbol local)
        {
            return EnumerateSelfAndDescendants(root)
                .OfType<ILocalReferenceOperation>()
                .Any(localRef => SymbolEqualityComparer.Default.Equals(localRef.Local, local));
        }

        static bool ContainsLabel(IOperation root)
        {
            return EnumerateSelfAndDescendants(root).Any(op => op is ILabeledOperation);
        }

        static IOperation GetRootOperation(IOperation operation)
        {
            IOperation current = operation;
            while (current.Parent is not null)
            {
                current = current.Parent;
            }

            return current;
        }

        static bool IsInsideOperation(IOperation candidate, IOperation container)
        {
            for (IOperation? current = candidate; current is not null; current = current.Parent)
            {
                if (ReferenceEquals(current, container))
                {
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

        static IOperation UnwrapDelegate(IOperation operation)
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
                    case IDelegateCreationOperation delegateCreation:
                        current = delegateCreation.Target;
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
                IsBoundedByCompileTimeConstantCounter(semanticModel, whileLoop.Condition, whileLoop))
            {
                return;
            }

            if (this.HasUnboundedHistoryGrowth(semanticModel, [whileLoop.Condition, whileLoop.Body]))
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
                IsBoundedByCompileTimeConstantCounter(semanticModel, doLoop.Condition, doLoop))
            {
                return;
            }

            if (this.HasUnboundedHistoryGrowth(semanticModel, [doLoop.Body, doLoop.Condition]))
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
                IsBoundedByCompileTimeConstantCounter(semanticModel, forLoop.Condition, forLoop))
            {
                return;
            }

            List<IOperation?> repeatedOperations = [forLoop.Condition, forLoop.Body, .. forLoop.AtLoopBottom];
            if (this.HasUnboundedHistoryGrowth(semanticModel, repeatedOperations))
            {
                reportDiagnostic(Diagnostic.Create(Rule, forStatement.ForKeyword.GetLocation(), orchestrationName));
            }
        }

        bool HasUnboundedHistoryGrowth(SemanticModel semanticModel, IEnumerable<IOperation?> loopOperations)
        {
            bool hasHistoryGrowingCall = false;
            bool hasContinueAsNew = false;
            HashSet<IMethodSymbol> visitedMethods = new(SymbolEqualityComparer.Default);
            HashSet<ILocalSymbol> visitedDelegateLocals = new(SymbolEqualityComparer.Default);

            foreach (IOperation? operation in loopOperations)
            {
                if (operation is null)
                {
                    continue;
                }

                this.InspectOperation(semanticModel, operation, visitedMethods, visitedDelegateLocals, ref hasHistoryGrowingCall, ref hasContinueAsNew);

                if (hasHistoryGrowingCall && hasContinueAsNew)
                {
                    break;
                }
            }

            return hasHistoryGrowingCall && !hasContinueAsNew;
        }

        void InspectOperation(
            SemanticModel semanticModel,
            IOperation operation,
            HashSet<IMethodSymbol> visitedMethods,
            HashSet<ILocalSymbol> visitedDelegateLocals,
            ref bool hasHistoryGrowingCall,
            ref bool hasContinueAsNew)
        {
            if (operation is IInvocationOperation invocation)
            {
                this.InspectInvocation(semanticModel, invocation, visitedMethods, visitedDelegateLocals, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                if (hasHistoryGrowingCall && hasContinueAsNew)
                {
                    return;
                }
            }

            this.InspectOperationTree(semanticModel, operation, visitedMethods, visitedDelegateLocals, ref hasHistoryGrowingCall, ref hasContinueAsNew);
        }

        void InspectOperationTree(
            SemanticModel semanticModel,
            IOperation rootOperation,
            HashSet<IMethodSymbol> visitedMethods,
            HashSet<ILocalSymbol> visitedDelegateLocals,
            ref bool hasHistoryGrowingCall,
            ref bool hasContinueAsNew)
        {
            foreach (IOperation child in rootOperation.ChildOperations)
            {
                // Declarations of lambdas or local functions inside a loop are not executed unless invoked or consumed.
                if (child is IAnonymousFunctionOperation or ILocalFunctionOperation)
                {
                    continue;
                }

                if (child is IInvocationOperation invocation)
                {
                    this.InspectInvocation(semanticModel, invocation, visitedMethods, visitedDelegateLocals, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                }

                if (hasHistoryGrowingCall && hasContinueAsNew)
                {
                    return;
                }

                this.InspectOperationTree(semanticModel, child, visitedMethods, visitedDelegateLocals, ref hasHistoryGrowingCall, ref hasContinueAsNew);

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
            HashSet<ILocalSymbol> visitedDelegateLocals,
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

            if (targetMethod.MethodKind == MethodKind.DelegateInvoke && invocation.Instance is not null)
            {
                this.InspectDelegateTarget(semanticModel, invocation.Instance, visitedMethods, visitedDelegateLocals, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                if (hasHistoryGrowingCall && hasContinueAsNew)
                {
                    return;
                }
            }

            bool targetHasSourceBody = this.HasSourceDeclaration(targetMethod);
            foreach (IArgumentOperation argument in invocation.Arguments)
            {
                if (targetHasSourceBody)
                {
                    HashSet<IParameterSymbol> visitedParameters = new(SymbolEqualityComparer.Default);
                    if (this.IsDelegateParameterInvoked(semanticModel, targetMethod, argument.Parameter, visitedParameters))
                    {
                        this.InspectDelegateTarget(semanticModel, argument.Value, visitedMethods, visitedDelegateLocals, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                    }
                }
                else
                {
                    bool ignoredContinueAsNew = false;
                    this.InspectDelegateTarget(semanticModel, argument.Value, visitedMethods, visitedDelegateLocals, ref hasHistoryGrowingCall, ref ignoredContinueAsNew);
                }

                if (hasHistoryGrowingCall && hasContinueAsNew)
                {
                    return;
                }
            }

            this.InspectMethodSymbol(semanticModel, targetMethod, visitedMethods, visitedDelegateLocals, ref hasHistoryGrowingCall, ref hasContinueAsNew);
        }

        void InspectDelegateTarget(
            SemanticModel semanticModel,
            IOperation candidate,
            HashSet<IMethodSymbol> visitedMethods,
            HashSet<ILocalSymbol> visitedDelegateLocals,
            ref bool hasHistoryGrowingCall,
            ref bool hasContinueAsNew)
        {
            IOperation unwrapped = UnwrapDelegate(candidate);
            switch (unwrapped)
            {
                case IAnonymousFunctionOperation anonymousFunction:
                    this.InspectOperation(semanticModel, anonymousFunction.Body, visitedMethods, visitedDelegateLocals, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                    break;

                case IMethodReferenceOperation methodReference:
                    if (methodReference.Method.IsEqualTo(this.KnownTypeSymbols.TaskOrchestrationContext, "ContinueAsNew"))
                    {
                        hasContinueAsNew = true;
                        break;
                    }

                    if (this.IsHistoryGrowingContextMethod(methodReference.Method))
                    {
                        hasHistoryGrowingCall = true;
                        break;
                    }

                    this.InspectMethodSymbol(semanticModel, methodReference.Method, visitedMethods, visitedDelegateLocals, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                    break;

                case ILocalReferenceOperation localReference
                    when localReference.Local.Type?.TypeKind == TypeKind.Delegate &&
                         visitedDelegateLocals.Add(localReference.Local):
                    this.InspectDelegateLocalAssignments(semanticModel, localReference.Local, localReference, visitedMethods, visitedDelegateLocals, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                    break;

                case IConditionalOperation conditional:
                    this.InspectDelegateTarget(semanticModel, conditional.WhenTrue, visitedMethods, visitedDelegateLocals, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                    if (hasHistoryGrowingCall && hasContinueAsNew && conditional.WhenFalse is not null)
                    {
                        return;
                    }

                    if (conditional.WhenFalse is not null)
                    {
                        this.InspectDelegateTarget(semanticModel, conditional.WhenFalse, visitedMethods, visitedDelegateLocals, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                    }

                    break;

                case ICoalesceOperation coalesce:
                    this.InspectDelegateTarget(semanticModel, coalesce.Value, visitedMethods, visitedDelegateLocals, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                    if (!(hasHistoryGrowingCall && hasContinueAsNew))
                    {
                        this.InspectDelegateTarget(semanticModel, coalesce.WhenNull, visitedMethods, visitedDelegateLocals, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                    }

                    break;
            }
        }

        void InspectDelegateLocalAssignments(
            SemanticModel semanticModel,
            ILocalSymbol delegateLocal,
            IOperation contextOperation,
            HashSet<IMethodSymbol> visitedMethods,
            HashSet<ILocalSymbol> visitedDelegateLocals,
            ref bool hasHistoryGrowingCall,
            ref bool hasContinueAsNew)
        {
            foreach (VariableDeclaratorSyntax declarator in delegateLocal.DeclaringSyntaxReferences
                .Select(syntaxRef => syntaxRef.GetSyntax())
                .OfType<VariableDeclaratorSyntax>()
                .Where(declarator => declarator.Initializer?.Value is not null && this.Compilation.ContainsSyntaxTree(declarator.SyntaxTree)))
            {
                SemanticModel declModel = semanticModel.SyntaxTree == declarator.SyntaxTree
                    ? semanticModel
                    : this.Compilation.GetSemanticModel(declarator.SyntaxTree);
                IOperation? declaratorOp = declModel.GetOperation(declarator);
                IOperation? initOp = declModel.GetOperation(declarator.Initializer!.Value);
                if (declaratorOp is not null &&
                    initOp is not null &&
                    CanDefinitionReachInvocation(declaratorOp, contextOperation, delegateLocal))
                {
                    this.InspectDelegateTarget(declModel, initOp, visitedMethods, visitedDelegateLocals, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                    if (hasHistoryGrowingCall && hasContinueAsNew)
                    {
                        return;
                    }
                }
            }

            IOperation rootOperation = GetRootOperation(contextOperation);
            foreach (ISimpleAssignmentOperation assign in EnumerateSelfAndDescendants(rootOperation)
                .OfType<ISimpleAssignmentOperation>()
                .Where(assign => IsLocalReference(assign.Target, delegateLocal) &&
                                 CanDefinitionReachInvocation(assign, contextOperation, delegateLocal)))
            {
                this.InspectDelegateTarget(semanticModel, assign.Value, visitedMethods, visitedDelegateLocals, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                if (hasHistoryGrowingCall && hasContinueAsNew)
                {
                    return;
                }
            }
        }

        bool HasSourceDeclaration(IMethodSymbol methodSymbol)
        {
            return methodSymbol.OriginalDefinition.DeclaringSyntaxReferences
                .Select(syntaxRef => syntaxRef.GetSyntax())
                .Any(syntax => syntax is (MethodDeclarationSyntax or LocalFunctionStatementSyntax) &&
                               this.Compilation.ContainsSyntaxTree(syntax.SyntaxTree));
        }

        bool IsDelegateParameterInvoked(
            SemanticModel semanticModel,
            IMethodSymbol methodSymbol,
            IParameterSymbol? parameter,
            HashSet<IParameterSymbol> visitedParameters)
        {
            if (parameter is null || parameter.Type.TypeKind != TypeKind.Delegate)
            {
                return false;
            }

            IParameterSymbol originalParameter = parameter.OriginalDefinition;
            if (!visitedParameters.Add(originalParameter))
            {
                return false;
            }

            foreach (SyntaxNode syntax in methodSymbol.OriginalDefinition.DeclaringSyntaxReferences
                .Select(syntaxRef => syntaxRef.GetSyntax())
                .Where(syntax => syntax is (MethodDeclarationSyntax or LocalFunctionStatementSyntax) &&
                                 this.Compilation.ContainsSyntaxTree(syntax.SyntaxTree)))
            {
                SemanticModel calleeModel = semanticModel.SyntaxTree == syntax.SyntaxTree
                    ? semanticModel
                    : this.Compilation.GetSemanticModel(syntax.SyntaxTree);
                IOperation? calleeOperation = calleeModel.GetOperation(syntax);
                if (calleeOperation is null)
                {
                    continue;
                }

                foreach (IInvocationOperation call in EnumerateSelfAndDescendants(calleeOperation).OfType<IInvocationOperation>())
                {
                    if (call.TargetMethod.MethodKind == MethodKind.DelegateInvoke &&
                        call.Instance is not null &&
                        ReferencesParameter(call.Instance, originalParameter))
                    {
                        return true;
                    }

                    if (call.Arguments.Any(forwardedArg =>
                        ReferencesParameter(forwardedArg.Value, originalParameter) &&
                        this.IsDelegateParameterInvoked(calleeModel, call.TargetMethod, forwardedArg.Parameter, visitedParameters)))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        void InspectMethodSymbol(
            SemanticModel semanticModel,
            IMethodSymbol targetMethod,
            HashSet<IMethodSymbol> visitedMethods,
            HashSet<ILocalSymbol> visitedDelegateLocals,
            ref bool hasHistoryGrowingCall,
            ref bool hasContinueAsNew)
        {
            IMethodSymbol methodDefinition = targetMethod.OriginalDefinition;
            if (!visitedMethods.Add(methodDefinition))
            {
                return;
            }

            foreach (SyntaxNode syntax in methodDefinition.DeclaringSyntaxReferences.Select(syntaxRef => syntaxRef.GetSyntax()))
            {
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
                    this.InspectOperationTree(calleeModel, calleeOperation, visitedMethods, visitedDelegateLocals, ref hasHistoryGrowingCall, ref hasContinueAsNew);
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
