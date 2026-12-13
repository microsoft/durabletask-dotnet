// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Concurrent;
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
/// Analyzer that reports a warning when an orchestration contains a potentially unbounded loop
/// (<c>while</c>, <c>do-while</c>, <c>for</c>, or backward <c>goto</c>) that schedules durable
/// <c>TaskOrchestrationContext</c> operations without calling <c>ContinueAsNew</c>.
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
    /// Visitor that inspects orchestration methods and their helpers for potentially unbounded loops
    /// that schedule durable operations without <c>ContinueAsNew</c>.
    /// </summary>
    public sealed class ContinueAsNewOrchestrationVisitor : MethodProbeOrchestrationVisitor
    {
        readonly ConcurrentDictionary<Location, byte> reportedLocations = new();
        readonly ConcurrentDictionary<(SyntaxNode, string), byte> visitedExtraSyntax = new();

        enum DelegateParameterUsage
        {
            None = 0,
            PassedToExternalMethod = 1,
            DirectlyInvoked = 2,
        }

        /// <inheritdoc/>
        public override bool Initialize()
        {
            return this.KnownTypeSymbols.TaskOrchestrationContext is not null;
        }

        /// <inheritdoc/>
        protected override void VisitMethod(SemanticModel semanticModel, SyntaxNode methodSyntax, IMethodSymbol methodSymbol, string orchestrationName, Action<Diagnostic> reportDiagnostic)
        {
            this.AnalyzeSyntaxSubtree(semanticModel, methodSyntax, orchestrationName, reportDiagnostic);
        }

        static bool IsBoundedLoop(SemanticModel semanticModel, IOperation? condition, ILoopOperation loopOperation)
        {
            return condition?.ConstantValue is { HasValue: true, Value: false } ||
                IsBoundedByCondition(semanticModel, condition, loopOperation) ||
                IsDeadlineBoundedTimerLoop(condition, loopOperation) ||
                HasExplicitBoundedExitGuard(semanticModel, loopOperation);
        }

        static bool IsBoundedByCondition(SemanticModel semanticModel, IOperation? condition, ILoopOperation loopOperation)
        {
            if (condition is null)
            {
                return false;
            }

            IOperation unwrapped = Unwrap(condition);
            if (IsCollectionAnyInvocation(unwrapped, out ISymbol? anyCollection) &&
                IsCollectionDrainedInLoop(anyCollection, loopOperation))
            {
                return true;
            }

            if (unwrapped is not IBinaryOperation binaryOp)
            {
                return false;
            }

            if (binaryOp.OperatorKind == BinaryOperatorKind.ConditionalAnd)
            {
                return IsBoundedByCondition(semanticModel, binaryOp.LeftOperand, loopOperation) ||
                    IsBoundedByCondition(semanticModel, binaryOp.RightOperand, loopOperation);
            }

            if (binaryOp.OperatorKind == BinaryOperatorKind.ConditionalOr)
            {
                return IsBoundedByCondition(semanticModel, binaryOp.LeftOperand, loopOperation) &&
                    IsBoundedByCondition(semanticModel, binaryOp.RightOperand, loopOperation);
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

            if (IsCollectionCountDrainCondition(left, binaryOp.OperatorKind, right, loopOperation) ||
                IsCollectionCountDrainCondition(right, FlipComparisonOperator(binaryOp.OperatorKind), left, loopOperation))
            {
                return true;
            }

            if (TryExtractCounterCandidate(left, out ILocalSymbol? leftCounter, out long? leftCondStep, out bool leftIsPostfix) &&
                IsBoundedCounterComparison(semanticModel, leftCounter!, leftCondStep, leftIsPostfix, binaryOp.OperatorKind, right, loopOperation))
            {
                return true;
            }

            if (TryExtractCounterCandidate(right, out ILocalSymbol? rightCounter, out long? rightCondStep, out bool rightIsPostfix) &&
                IsBoundedCounterComparison(semanticModel, rightCounter!, rightCondStep, rightIsPostfix, FlipComparisonOperator(binaryOp.OperatorKind), left, loopOperation))
            {
                return true;
            }

            return false;
        }

        static bool TryExtractCounterCandidate(
            IOperation operand,
            out ILocalSymbol? counter,
            out long? conditionStepDelta,
            out bool isConditionIncrementPostfix)
        {
            conditionStepDelta = null;
            isConditionIncrementPostfix = false;
            if (operand is ILocalReferenceOperation localRef)
            {
                counter = localRef.Local;
                return true;
            }

            if (operand is IIncrementOrDecrementOperation incDec &&
                Unwrap(incDec.Target) is ILocalReferenceOperation targetLocal)
            {
                counter = targetLocal.Local;
                conditionStepDelta = incDec.Kind == OperationKind.Increment ? 1L : -1L;
                isConditionIncrementPostfix = incDec.IsPostfix;
                return true;
            }

            counter = null;
            return false;
        }

        static BinaryOperatorKind FlipComparisonOperator(BinaryOperatorKind operatorKind) => operatorKind switch
        {
            BinaryOperatorKind.LessThan => BinaryOperatorKind.GreaterThan,
            BinaryOperatorKind.LessThanOrEqual => BinaryOperatorKind.GreaterThanOrEqual,
            BinaryOperatorKind.GreaterThan => BinaryOperatorKind.LessThan,
            BinaryOperatorKind.GreaterThanOrEqual => BinaryOperatorKind.LessThanOrEqual,
            _ => operatorKind,
        };

        static bool IsBoundedCounterComparison(
            SemanticModel semanticModel,
            ILocalSymbol counter,
            long? conditionStepDelta,
            bool isConditionIncrementPostfix,
            BinaryOperatorKind comparisonOperator,
            IOperation boundOperand,
            ILoopOperation loopOperation)
        {
            if (!TryGetIntegralTypeRange(counter.Type, out long typeMin, out long typeMax) ||
                !ValidateCounterInitializationAndScope(semanticModel, counter, loopOperation, out long initialValue, out bool hasKnownInitialConstant) ||
                !TryGetValidatedLoopCounterStep(semanticModel, counter, conditionStepDelta, loopOperation, out long stepDelta, out bool hasConstantStep))
            {
                return false;
            }

            bool isDoWhile = loopOperation is IWhileLoopOperation { ConditionIsTop: false };
            if (conditionStepDelta.HasValue)
            {
                if (isDoWhile || !hasKnownInitialConstant || !hasConstantStep ||
                    !TryGetBoundedConstantExpressionValue(semanticModel, boundOperand, loopOperation, out long condBoundValue))
                {
                    return false;
                }

                long effectiveInitial = isConditionIncrementPostfix ? initialValue : initialValue + stepDelta;
                if (effectiveInitial < typeMin || effectiveInitial > typeMax)
                {
                    return false;
                }

                return EstablishIterationBound(
                    effectiveInitial,
                    comparisonOperator,
                    condBoundValue,
                    stepDelta,
                    isDoWhile: false,
                    typeMin,
                    typeMax,
                    extraPostCheckSteps: isConditionIncrementPostfix ? 1 : 0);
            }

            if (TryGetBoundedConstantExpressionValue(semanticModel, boundOperand, loopOperation, out long boundValue))
            {
                return hasKnownInitialConstant && hasConstantStep
                    ? EstablishIterationBound(initialValue, comparisonOperator, boundValue, stepDelta, isDoWhile, typeMin, typeMax)
                    : IsCompatibleDynamicStepDirection(comparisonOperator, stepDelta, counter.Type);
            }

            return IsBoundedRuntimeBoundExpression(semanticModel, boundOperand, counter, loopOperation) &&
                IsCompatibleDynamicStepDirection(comparisonOperator, stepDelta, counter.Type);
        }

        static bool IsCompatibleDynamicStepDirection(BinaryOperatorKind comparisonOperator, long stepSignOrDelta, ITypeSymbol? counterType)
        {
            if (counterType?.SpecialType is not (
                SpecialType.System_Int32 or
                SpecialType.System_UInt32 or
                SpecialType.System_Int64 or
                SpecialType.System_UInt64 or
                SpecialType.System_Int16 or
                SpecialType.System_UInt16))
            {
                return false;
            }

            return comparisonOperator switch
            {
                BinaryOperatorKind.LessThan or BinaryOperatorKind.LessThanOrEqual => stepSignOrDelta > 0,
                BinaryOperatorKind.GreaterThan or BinaryOperatorKind.GreaterThanOrEqual => stepSignOrDelta < 0,
                _ => false,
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
                !IsLocalModifiedBeforeOrDuringLoop(localRef.Local, loopOperation, rootOperation) &&
                TryGetLocalInitializerConstant(semanticModel, localRef.Local, out value))
            {
                return true;
            }

            if (operand is IFieldReferenceOperation { Field: { IsReadOnly: true } field } &&
                TryGetFieldInitializerIntegralConstant(semanticModel.Compilation, field, out value) &&
                value >= -MaxBoundedLoopConstant && value <= MaxBoundedLoopConstant)
            {
                return true;
            }

            value = 0;
            return false;
        }

        static bool IsBoundedRuntimeBoundExpression(
            SemanticModel semanticModel,
            IOperation operand,
            ILocalSymbol counter,
            ILoopOperation loopOperation)
        {
            IOperation unwrapped = Unwrap(operand);
            if (unwrapped.ConstantValue.HasValue)
            {
                return TryGetBoundedIntegralConstant(unwrapped.ConstantValue, out _);
            }

            IOperation rootOperation = GetRootOperation(loopOperation);
            return unwrapped switch
            {
                IParameterReferenceOperation paramRef => !IsSymbolModifiedInOperation(paramRef.Parameter, loopOperation),
                IFieldReferenceOperation { Field: { IsReadOnly: true } field } =>
                    !TryGetFieldInitializerIntegralConstant(semanticModel.Compilation, field, out long fieldConst) ||
                    (fieldConst >= -MaxBoundedLoopConstant && fieldConst <= MaxBoundedLoopConstant),
                IPropertyReferenceOperation propRef =>
                    !string.Equals(propRef.Property.Name, "CurrentUtcDateTime", StringComparison.Ordinal) &&
                    !ReferencesLocal(propRef, counter) &&
                    !IsPropertyTargetModifiedInLoop(propRef, loopOperation),
                ILocalReferenceOperation localRef
                    when !SymbolEqualityComparer.Default.Equals(localRef.Local, counter) &&
                         !IsLocalModifiedBeforeOrDuringLoop(localRef.Local, loopOperation, rootOperation) =>
                    HasBoundedLocalInitializer(semanticModel, localRef.Local, counter),
                IInvocationOperation { TargetMethod.Name: "Min" or "Max" or "Count" } invocation =>
                    !ReferencesLocal(invocation, counter),
                IBinaryOperation { OperatorKind: BinaryOperatorKind.Add or BinaryOperatorKind.Subtract or BinaryOperatorKind.Divide or BinaryOperatorKind.Multiply } binary =>
                    !ReferencesLocal(binary, counter) &&
                    (IsBoundedRuntimeBoundExpression(semanticModel, binary.LeftOperand, counter, loopOperation) ||
                     IsBoundedRuntimeBoundExpression(semanticModel, binary.RightOperand, counter, loopOperation)),
                _ => false,
            };
        }

        static bool HasBoundedLocalInitializer(SemanticModel semanticModel, ILocalSymbol local, ILocalSymbol counter)
        {
            foreach (VariableDeclaratorSyntax declarator in local.DeclaringSyntaxReferences
                .Select(syntaxRef => syntaxRef.GetSyntax())
                .OfType<VariableDeclaratorSyntax>()
                .Where(declarator => declarator.Initializer?.Value is not null && declarator.SyntaxTree == semanticModel.SyntaxTree))
            {
                Optional<object?> constVal = semanticModel.GetConstantValue(declarator.Initializer!.Value);
                if (constVal.HasValue)
                {
                    return TryGetBoundedIntegralConstant(constVal, out _);
                }

                IOperation? initOp = semanticModel.GetOperation(declarator.Initializer.Value);
                if (initOp is not null && !ReferencesLocal(initOp, counter))
                {
                    if (Unwrap(initOp) is IConditionalOperation conditionalInit)
                    {
                        return (conditionalInit.WhenTrue is null || !conditionalInit.WhenTrue.ConstantValue.HasValue || TryGetBoundedIntegralConstant(conditionalInit.WhenTrue.ConstantValue, out _)) &&
                            (conditionalInit.WhenFalse is null || !conditionalInit.WhenFalse.ConstantValue.HasValue || TryGetBoundedIntegralConstant(conditionalInit.WhenFalse.ConstantValue, out _));
                    }

                    return true;
                }
            }

            return false;
        }

        static bool IsPropertyTargetModifiedInLoop(IPropertyReferenceOperation propRef, ILoopOperation loopOperation)
        {
            if (IsSymbolModifiedInOperation(propRef.Property, loopOperation))
            {
                return true;
            }

            for (IOperation? instance = propRef.Instance; instance is not null;)
            {
                IOperation unwrappedInstance = Unwrap(instance);
                if (TryGetReferencedSymbol(unwrappedInstance, out ISymbol? receiverSymbol) &&
                    receiverSymbol is not null)
                {
                    if (IsSymbolModifiedInOperation(receiverSymbol, loopOperation))
                    {
                        return true;
                    }

                    bool hasMutatingCall = EnumerateSelfAndDescendants(loopOperation)
                        .OfType<IInvocationOperation>()
                        .Any(call => call.Instance is not null &&
                            TryGetReferencedSymbol(call.Instance, out ISymbol? callTarget) &&
                            SymbolEqualityComparer.Default.Equals(callTarget, receiverSymbol) &&
                            call.TargetMethod.Name is ("Add" or "AddRange" or "Insert" or "Enqueue" or "Push"));
                    if (hasMutatingCall)
                    {
                        return true;
                    }
                }

                instance = unwrappedInstance switch
                {
                    IPropertyReferenceOperation parentProp => parentProp.Instance,
                    IFieldReferenceOperation parentField => parentField.Instance,
                    _ => null,
                };
            }

            return false;
        }

        static bool IsCollectionAnyInvocation(IOperation operation, out ISymbol? collectionSymbol)
        {
            if (operation is IInvocationOperation { TargetMethod.Name: "Any" } invocation)
            {
                IOperation? target = invocation.Instance ?? (invocation.Arguments.Length == 1 ? invocation.Arguments[0].Value : null);
                if (target is not null && TryGetReferencedSymbol(target, out collectionSymbol))
                {
                    return true;
                }
            }

            collectionSymbol = null;
            return false;
        }

        static bool IsCollectionCountDrainCondition(
            IOperation countSide,
            BinaryOperatorKind operatorKind,
            IOperation boundSide,
            ILoopOperation loopOperation)
        {
            return operatorKind is (BinaryOperatorKind.GreaterThan or BinaryOperatorKind.GreaterThanOrEqual or BinaryOperatorKind.NotEquals) &&
                TryGetBoundedIntegralConstant(boundSide.ConstantValue, out long boundConst) &&
                boundConst >= 0 &&
                countSide is IPropertyReferenceOperation { Property.Name: "Count" or "Length", Instance: IOperation instance } &&
                TryGetReferencedSymbol(instance, out ISymbol? collectionSymbol) &&
                IsCollectionDrainedInLoop(collectionSymbol, loopOperation);
        }

        static bool IsCollectionDrainedInLoop(ISymbol? collectionSymbol, ILoopOperation loopOperation)
        {
            if (collectionSymbol is null || loopOperation.Body is null)
            {
                return false;
            }

            if (!HasUnconditionalCollectionDrainInBody(loopOperation.Body, collectionSymbol))
            {
                return false;
            }

            foreach (IInvocationOperation call in EnumerateExecutableOperations(loopOperation.Body).OfType<IInvocationOperation>())
            {
                if (call.Instance is null || !TryGetReferencedSymbol(call.Instance, out ISymbol? targetSymbol) ||
                    !SymbolEqualityComparer.Default.Equals(targetSymbol, collectionSymbol))
                {
                    continue;
                }

                if (call.TargetMethod.Name is ("Add" or "AddRange" or "Insert" or "Enqueue" or "Push") &&
                    !IsInsideInnerLoop(call, loopOperation))
                {
                    return false;
                }
            }

            return true;
        }

        static bool HasUnconditionalCollectionDrainInBody(IOperation loopBody, ISymbol collectionSymbol)
        {
            if (loopBody is IBlockOperation block)
            {
                foreach (IOperation statement in block.Operations)
                {
                    if (IsUnconditionalCollectionDrainStatement(statement, collectionSymbol))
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

            return IsUnconditionalCollectionDrainStatement(loopBody, collectionSymbol);
        }

        static bool IsUnconditionalCollectionDrainStatement(IOperation statement, ISymbol collectionSymbol)
        {
            if (statement is not (IExpressionStatementOperation or IVariableDeclarationGroupOperation))
            {
                return false;
            }

            return EnumerateUnconditionalOperations(statement)
                .OfType<IInvocationOperation>()
                .Any(call =>
                    call.Instance is not null &&
                    TryGetReferencedSymbol(call.Instance, out ISymbol? targetSymbol) &&
                    SymbolEqualityComparer.Default.Equals(targetSymbol, collectionSymbol) &&
                    call.TargetMethod.Name is ("Remove" or "RemoveAt" or "Dequeue" or "Pop"));
        }

        static bool IsInsideInnerLoop(IOperation operation, ILoopOperation outerLoop)
        {
            for (IOperation? current = operation.Parent; current is not null && !ReferenceEquals(current, outerLoop); current = current.Parent)
            {
                if (current is ILoopOperation)
                {
                    return true;
                }
            }

            return false;
        }

        static bool TryGetReferencedSymbol(IOperation operation, out ISymbol? symbol)
        {
            symbol = Unwrap(operation) switch
            {
                ILocalReferenceOperation localRef => localRef.Local,
                IParameterReferenceOperation paramRef => paramRef.Parameter,
                IFieldReferenceOperation fieldRef => fieldRef.Field,
                IPropertyReferenceOperation propRef => propRef.Property,
                _ => null,
            };

            return symbol is not null;
        }

        static bool IsDeadlineBoundedTimerLoop(IOperation? condition, ILoopOperation loopOperation)
        {
            if (condition is null || loopOperation.Body is null ||
                Unwrap(condition) is not IBinaryOperation binaryOp)
            {
                return false;
            }

            IOperation left = Unwrap(binaryOp.LeftOperand);
            IOperation right = Unwrap(binaryOp.RightOperand);

            IOperation? currentUtcSide = null;
            IOperation? deadlineSide = null;

            if (binaryOp.OperatorKind is (BinaryOperatorKind.LessThan or BinaryOperatorKind.LessThanOrEqual))
            {
                currentUtcSide = left;
                deadlineSide = right;
            }
            else if (binaryOp.OperatorKind is (BinaryOperatorKind.GreaterThan or BinaryOperatorKind.GreaterThanOrEqual))
            {
                currentUtcSide = right;
                deadlineSide = left;
            }

            if (currentUtcSide is null || deadlineSide is null ||
                !IsCurrentUtcDateTimeProperty(currentUtcSide) ||
                !IsInvariantDeadlineSymbol(deadlineSide, loopOperation))
            {
                return false;
            }

            return HasUnconditionalTimerStepInBody(loopOperation.Body);
        }

        static bool IsCurrentUtcDateTimeProperty(IOperation operation)
        {
            return Unwrap(operation) is IPropertyReferenceOperation propRef &&
                string.Equals(propRef.Property.Name, "CurrentUtcDateTime", StringComparison.Ordinal) &&
                IsDateTimeOrDateTimeOffsetType(propRef.Type);
        }

        static bool IsInvariantDeadlineSymbol(IOperation deadlineSide, ILoopOperation loopOperation)
        {
            IOperation unwrapped = Unwrap(deadlineSide);
            if (!IsDateTimeOrDateTimeOffsetType(unwrapped.Type))
            {
                return false;
            }

            ISymbol? deadlineSymbol = unwrapped switch
            {
                ILocalReferenceOperation localRef => localRef.Local,
                IParameterReferenceOperation paramRef => paramRef.Parameter,
                IFieldReferenceOperation { Field: { IsReadOnly: true } field } => field,
                _ => null,
            };

            if (deadlineSymbol is null)
            {
                return false;
            }

            if (deadlineSymbol.DeclaringSyntaxReferences.Any(r => loopOperation.Syntax.Span.Contains(r.Span)))
            {
                return false;
            }

            return !IsSymbolModifiedInOperation(deadlineSymbol, loopOperation);
        }

        static bool HasUnconditionalTimerStepInBody(IOperation loopBody)
        {
            if (loopBody is IBlockOperation block)
            {
                foreach (IOperation statement in block.Operations)
                {
                    if (IsUnconditionalTimerStatement(statement))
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

            return IsUnconditionalTimerStatement(loopBody);
        }

        static bool IsUnconditionalTimerStatement(IOperation statement)
        {
            return statement is (IExpressionStatementOperation or IVariableDeclarationGroupOperation) &&
                EnumerateUnconditionalOperations(statement)
                    .OfType<IInvocationOperation>()
                    .Any(inv => string.Equals(inv.TargetMethod.Name, "CreateTimer", StringComparison.Ordinal));
        }

        static bool IsDateTimeOrDateTimeOffsetType(ITypeSymbol? type)
        {
            return type is not null &&
                (type.SpecialType == SpecialType.System_DateTime ||
                 (type.Name is ("DateTime" or "DateTimeOffset") && type.ContainingNamespace?.ToDisplayString() == "System"));
        }

        static bool HasExplicitBoundedExitGuard(SemanticModel semanticModel, ILoopOperation loopOperation)
        {
            if (loopOperation.Body is not IBlockOperation bodyBlock)
            {
                return false;
            }

            foreach (IOperation statement in bodyBlock.Operations)
            {
                if (statement is IConditionalOperation { WhenTrue: IOperation whenTrue } conditional &&
                    UnconditionallyExitsLoop(whenTrue, loopOperation) &&
                    IsGuaranteedCounterExitCondition(semanticModel, conditional.Condition, loopOperation))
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

        static bool IsGuaranteedCounterExitCondition(
            SemanticModel semanticModel,
            IOperation condition,
            ILoopOperation loopOperation)
        {
            IOperation unwrapped = Unwrap(condition);
            if (unwrapped is not IBinaryOperation binaryOp)
            {
                return false;
            }

            if (binaryOp.OperatorKind == BinaryOperatorKind.ConditionalOr)
            {
                return IsGuaranteedCounterExitCondition(semanticModel, binaryOp.LeftOperand, loopOperation) ||
                    IsGuaranteedCounterExitCondition(semanticModel, binaryOp.RightOperand, loopOperation);
            }

            BinaryOperatorKind? negatedOperator = binaryOp.OperatorKind switch
            {
                BinaryOperatorKind.GreaterThanOrEqual => BinaryOperatorKind.LessThan,
                BinaryOperatorKind.GreaterThan => BinaryOperatorKind.LessThanOrEqual,
                BinaryOperatorKind.LessThanOrEqual => BinaryOperatorKind.GreaterThan,
                BinaryOperatorKind.LessThan => BinaryOperatorKind.GreaterThanOrEqual,
                BinaryOperatorKind.Equals => BinaryOperatorKind.NotEquals,
                _ => null,
            };

            if (negatedOperator is null)
            {
                return false;
            }

            IOperation left = Unwrap(binaryOp.LeftOperand);
            IOperation right = Unwrap(binaryOp.RightOperand);

            if (left is ILocalReferenceOperation leftCounter &&
                IsBoundedCounterComparison(semanticModel, leftCounter.Local, null, false, negatedOperator.Value, right, loopOperation))
            {
                return true;
            }

            if (right is ILocalReferenceOperation rightCounter &&
                IsBoundedCounterComparison(semanticModel, rightCounter.Local, null, false, FlipComparisonOperator(negatedOperator.Value), left, loopOperation))
            {
                return true;
            }

            return false;
        }

        static bool UnconditionallyExitsLoop(IOperation branchBody, ILoopOperation loopOperation)
        {
            return branchBody switch
            {
                IReturnOperation or IThrowOperation => true,
                IBranchOperation { BranchKind: BranchKind.Break } breakOp =>
                    !IsInsideInnerLoopOrSwitch(breakOp, loopOperation),
                IBlockOperation block =>
                    !ContainsLabel(block) &&
                    block.Operations.Any(stmt => UnconditionallyExitsLoop(stmt, loopOperation)),
                _ => false,
            };
        }

        static bool IsInsideInnerLoopOrSwitch(IOperation operation, ILoopOperation outerLoop)
        {
            for (IOperation? current = operation.Parent; current is not null && !ReferenceEquals(current, outerLoop); current = current.Parent)
            {
                if (current is ILoopOperation or ISwitchOperation)
                {
                    return true;
                }
            }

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

        static bool TryGetFieldInitializerIntegralConstant(Compilation compilation, IFieldSymbol field, out long value)
        {
            if (field.HasConstantValue && TryGetIntegralConstant(new Optional<object?>(field.ConstantValue), out value))
            {
                return true;
            }

            foreach (VariableDeclaratorSyntax declarator in field.DeclaringSyntaxReferences
                .Select(syntaxRef => syntaxRef.GetSyntax())
                .OfType<VariableDeclaratorSyntax>()
                .Where(declarator => declarator.Initializer?.Value is not null && compilation.ContainsSyntaxTree(declarator.SyntaxTree)))
            {
                SemanticModel model = compilation.GetSemanticModel(declarator.SyntaxTree);
                if (TryGetIntegralConstant(model.GetConstantValue(declarator.Initializer!.Value), out value))
                {
                    return true;
                }
            }

            value = 0;
            return false;
        }

        static bool TryGetBoundedIntegralConstant(Optional<object?> constantValue, out long numericValue)
        {
            return TryGetIntegralConstant(constantValue, out numericValue) &&
                numericValue >= -MaxBoundedLoopConstant && numericValue <= MaxBoundedLoopConstant;
        }

        static bool TryGetIntegralConstant(Optional<object?> constantValue, out long numericValue)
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
                    return true;
                case long l:
                    numericValue = l;
                    return true;
                case short s:
                    numericValue = s;
                    return true;
                case byte b:
                    numericValue = b;
                    return true;
                case sbyte sb:
                    numericValue = sb;
                    return true;
                case uint ui:
                    numericValue = ui;
                    return true;
                case ushort us:
                    numericValue = us;
                    return true;
                case ulong ul when ul <= long.MaxValue:
                    numericValue = (long)ul;
                    return true;
                default:
                    return false;
            }
        }

        static bool TryGetIntegralTypeRange(ITypeSymbol? type, out long typeMin, out long typeMax)
        {
            (typeMin, typeMax, bool ok) = type?.SpecialType switch
            {
                SpecialType.System_SByte => (sbyte.MinValue, sbyte.MaxValue, true),
                SpecialType.System_Byte => (byte.MinValue, byte.MaxValue, true),
                SpecialType.System_Int16 => (short.MinValue, short.MaxValue, true),
                SpecialType.System_UInt16 => (ushort.MinValue, ushort.MaxValue, true),
                SpecialType.System_Int32 => (int.MinValue, int.MaxValue, true),
                SpecialType.System_UInt32 => (uint.MinValue, uint.MaxValue, true),
                SpecialType.System_Int64 => (long.MinValue, long.MaxValue, true),
                SpecialType.System_UInt64 => (0L, long.MaxValue, true),
                _ => (0L, 0L, false),
            };

            return ok;
        }

        static bool ValidateCounterInitializationAndScope(
            SemanticModel semanticModel,
            ILocalSymbol counter,
            ILoopOperation loopOperation,
            out long initialValue,
            out bool hasKnownInitialConstant)
        {
            initialValue = 0;
            hasKnownInitialConstant = false;

            if (!TryGetIntegralTypeRange(counter.Type, out long typeMin, out long typeMax))
            {
                return false;
            }

            if (loopOperation is IForLoopOperation forLoop)
            {
                if (TryValidateForInitializer(counter, forLoop.Before, out initialValue, out hasKnownInitialConstant))
                {
                    return !hasKnownInitialConstant || (initialValue >= typeMin && initialValue <= typeMax);
                }

                if (forLoop.Before.Any(b => IsLocalModifiedInOperation(counter, b)))
                {
                    return false;
                }
            }

            if (TryGetLocalInitializerConstant(semanticModel, counter, out initialValue))
            {
                hasKnownInitialConstant = true;
                if (initialValue < typeMin || initialValue > typeMax)
                {
                    return false;
                }
            }
            else if (!HasAnyLocalInitializer(semanticModel, counter))
            {
                return false;
            }

            IOperation rootOperation = GetRootOperation(loopOperation);
            return !IsLocalModifiedBeforeOrDuringLoop(counter, loopOperation, rootOperation);
        }

        static bool HasAnyLocalInitializer(SemanticModel semanticModel, ILocalSymbol local)
        {
            return local.DeclaringSyntaxReferences
                .Select(syntaxRef => syntaxRef.GetSyntax())
                .OfType<VariableDeclaratorSyntax>()
                .Any(declarator => declarator.Initializer?.Value is not null && declarator.SyntaxTree == semanticModel.SyntaxTree);
        }

        static bool IsLocalModifiedBeforeOrDuringLoop(ILocalSymbol local, ILoopOperation loopOperation, IOperation rootOperation)
        {
            foreach (IOperation op in EnumerateSelfAndDescendants(rootOperation))
            {
                if (IsInsideOperation(op, loopOperation) || !IsDirectModificationOfLocal(op, local))
                {
                    continue;
                }

                if (op.Syntax.SpanStart >= loopOperation.Syntax.Span.End &&
                    !SharesEnclosingLoop(op, loopOperation) &&
                    !ContainsLabel(rootOperation))
                {
                    continue;
                }

                return true;
            }

            return false;
        }

        static bool TryValidateForInitializer(
            ILocalSymbol counter,
            ImmutableArray<IOperation> beforeOperations,
            out long initialValue,
            out bool hasKnownConstant)
        {
            initialValue = 0;
            hasKnownConstant = false;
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
                        if (initValue is null)
                        {
                            return false;
                        }

                        IOperation unwrappedInit = Unwrap(initValue);
                        if (unwrappedInit.ConstantValue.HasValue)
                        {
                            if (!TryGetBoundedIntegralConstant(unwrappedInit.ConstantValue, out initialValue))
                            {
                                return false;
                            }

                            hasKnownConstant = true;
                        }

                        foundInitializer = true;
                    }
                    else if (op is ISimpleAssignmentOperation assign && IsLocalReference(assign.Target, counter))
                    {
                        if (!TryGetBoundedIntegralConstant(Unwrap(assign.Value).ConstantValue, out initialValue))
                        {
                            return false;
                        }

                        hasKnownConstant = true;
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
            SemanticModel semanticModel,
            ILocalSymbol counter,
            long? conditionStepDelta,
            ILoopOperation loopOperation,
            out long stepDelta,
            out bool hasConstantStep)
        {
            stepDelta = 0;
            hasConstantStep = false;

            IOperation? condition = loopOperation switch
            {
                IWhileLoopOperation whileLoop => whileLoop.Condition,
                IForLoopOperation forLoop => forLoop.Condition,
                _ => null,
            };

            if (conditionStepDelta.HasValue)
            {
                int condMods = condition is null ? 0 : EnumerateSelfAndDescendants(condition).Count(op => IsDirectModificationOfLocal(op, counter));
                if (condMods != 1 ||
                    (loopOperation is IForLoopOperation forLoopCond && forLoopCond.AtLoopBottom.Any(b => IsLocalModifiedInOperation(counter, b))) ||
                    (loopOperation.Body is not null && IsLocalModifiedInOperation(counter, loopOperation.Body)))
                {
                    return false;
                }

                stepDelta = conditionStepDelta.Value;
                hasConstantStep = true;
                return true;
            }

            if (condition is not null && IsLocalModifiedInOperation(counter, condition))
            {
                return false;
            }

            List<(long Delta, bool IsConstant)> steps = [];
            bool hasUnconditionalStep = false;

            if (loopOperation is IForLoopOperation forLoopWithBottom)
            {
                foreach (IOperation bottomOp in forLoopWithBottom.AtLoopBottom)
                {
                    if (!ValidateCounterModificationsInSubtree(semanticModel, counter, bottomOp, loopOperation, steps))
                    {
                        return false;
                    }

                    if (IsUnconditionalStepStatement(bottomOp, counter, semanticModel, loopOperation))
                    {
                        hasUnconditionalStep = true;
                    }
                }
            }

            if (loopOperation.Body is not null)
            {
                if (!ValidateCounterModificationsInSubtree(semanticModel, counter, loopOperation.Body, loopOperation, steps))
                {
                    return false;
                }

                if (HasUnconditionalStepInBody(loopOperation.Body, counter, semanticModel, loopOperation))
                {
                    hasUnconditionalStep = true;
                }
            }

            if (!hasUnconditionalStep || steps.Count != 1)
            {
                return false;
            }

            stepDelta = steps[0].Delta;
            hasConstantStep = steps[0].IsConstant;
            return true;
        }

        static bool ValidateCounterModificationsInSubtree(
            SemanticModel semanticModel,
            ILocalSymbol counter,
            IOperation root,
            ILoopOperation loopOperation,
            List<(long Delta, bool IsConstant)> steps)
        {
            foreach (IOperation op in EnumerateSelfAndDescendants(root))
            {
                if (!IsDirectModificationOfLocal(op, counter))
                {
                    continue;
                }

                if (!TryGetCounterStepDelta(semanticModel, op, counter, loopOperation, out long delta, out bool isConstant))
                {
                    return false;
                }

                steps.Add((delta, isConstant));
            }

            return true;
        }

        static bool HasUnconditionalStepInBody(
            IOperation loopBody,
            ILocalSymbol counter,
            SemanticModel semanticModel,
            ILoopOperation? loopOperation = null)
        {
            if (loopBody is IBlockOperation block)
            {
                foreach (IOperation statement in block.Operations)
                {
                    if (IsUnconditionalStepStatement(statement, counter, semanticModel, loopOperation))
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

            return IsUnconditionalStepStatement(loopBody, counter, semanticModel, loopOperation);
        }

        static bool IsUnconditionalStepStatement(
            IOperation statement,
            ILocalSymbol counter,
            SemanticModel semanticModel,
            ILoopOperation? loopOperation = null)
        {
            IOperation unwrapped = statement is IExpressionStatementOperation exprStmt
                ? Unwrap(exprStmt.Operation)
                : Unwrap(statement);

            if (TryGetCounterStepDelta(semanticModel, unwrapped, counter, loopOperation, out _, out _))
            {
                return true;
            }

            if (statement is IVariableDeclarationGroupOperation or IExpressionStatementOperation)
            {
                return EnumerateUnconditionalOperations(statement)
                    .Any(child => TryGetCounterStepDelta(semanticModel, child, counter, loopOperation, out _, out _));
            }

            return statement is IWhileLoopOperation { Body: IOperation innerBody } innerWhile &&
                (!innerWhile.ConditionIsTop || IsPairedInFlightFillLoop(innerWhile, loopOperation, counter)) &&
                HasUnconditionalStepInBody(innerBody, counter, semanticModel, innerWhile);
        }

        static bool IsPairedInFlightFillLoop(
            IWhileLoopOperation innerWhile,
            ILoopOperation? outerLoop,
            ILocalSymbol counter)
        {
            if (innerWhile.Condition is null ||
                innerWhile.Condition.ConstantValue is { HasValue: true, Value: false } ||
                !ReferencesLocal(innerWhile.Condition, counter))
            {
                return false;
            }

            IOperation? outerCondition = outerLoop switch
            {
                IWhileLoopOperation outerWhile => outerWhile.Condition,
                IForLoopOperation outerFor => outerFor.Condition,
                _ => null,
            };

            return outerCondition is not null &&
                Unwrap(outerCondition) is IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalOr };
        }

        static IEnumerable<IOperation> EnumerateUnconditionalOperations(IOperation root)
        {
            yield return root;
            foreach (IOperation child in root.ChildOperations)
            {
                if (child is IConditionalOperation or ICoalesceOperation or ISwitchOperation or ILoopOperation or IAnonymousFunctionOperation or ILocalFunctionOperation or
                    IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr })
                {
                    continue;
                }

                foreach (IOperation descendant in EnumerateUnconditionalOperations(child))
                {
                    yield return descendant;
                }
            }
        }

        static bool ContainsLoopRepeatingBranch(IOperation statement)
        {
            return EnumerateSelfAndDescendants(statement)
                .Any(op => op is IBranchOperation { BranchKind: BranchKind.Continue or BranchKind.GoTo } or ILabeledOperation);
        }

        static bool TryGetCounterStepDelta(
            SemanticModel semanticModel,
            IOperation op,
            ILocalSymbol counter,
            ILoopOperation? loopOperation,
            out long delta,
            out bool isConstant)
        {
            delta = 0;
            isConstant = true;

            switch (op)
            {
                case IIncrementOrDecrementOperation incDec when IsLocalReference(incDec.Target, counter):
                    delta = incDec.Kind == OperationKind.Increment ? 1 : -1;
                    return true;

                case ICompoundAssignmentOperation compound
                    when (compound.OperatorKind is BinaryOperatorKind.Add or BinaryOperatorKind.Subtract) &&
                         IsLocalReference(compound.Target, counter):
                    return TryEvaluateStepOperand(
                        semanticModel,
                        UnwrapValuePreserving(compound.Value, counter.Type),
                        compound.OperatorKind == BinaryOperatorKind.Add ? 1 : -1,
                        counter,
                        loopOperation,
                        out delta,
                        out isConstant);

                case ISimpleAssignmentOperation assign
                    when IsLocalReference(assign.Target, counter) &&
                         UnwrapValuePreserving(assign.Value, counter.Type) is IBinaryOperation bin &&
                         (bin.OperatorKind is BinaryOperatorKind.Add or BinaryOperatorKind.Subtract):
                    IOperation leftOp = UnwrapValuePreserving(bin.LeftOperand, counter.Type);
                    IOperation rightOp = UnwrapValuePreserving(bin.RightOperand, counter.Type);
                    long sign = bin.OperatorKind == BinaryOperatorKind.Add ? 1 : -1;

                    if (IsLocalReference(leftOp, counter))
                    {
                        return TryEvaluateStepOperand(semanticModel, rightOp, sign, counter, loopOperation, out delta, out isConstant);
                    }

                    return bin.OperatorKind == BinaryOperatorKind.Add &&
                        IsLocalReference(rightOp, counter) &&
                        TryEvaluateStepOperand(semanticModel, leftOp, 1, counter, loopOperation, out delta, out isConstant);

                default:
                    return false;
            }
        }

        static bool TryEvaluateStepOperand(
            SemanticModel semanticModel,
            IOperation stepOperand,
            long sign,
            ILocalSymbol counter,
            ILoopOperation? loopOperation,
            out long delta,
            out bool isConstant)
        {
            delta = 0;
            isConstant = true;

            if (TryGetBoundedIntegralConstant(stepOperand.ConstantValue, out long constVal) ||
                (loopOperation is not null &&
                 !ReferencesLocal(stepOperand, counter) &&
                 TryGetBoundedConstantExpressionValue(semanticModel, stepOperand, loopOperation, out constVal)))
            {
                if (constVal == 0)
                {
                    return false;
                }

                delta = sign * constVal;
                return true;
            }

            return false;
        }

        static IOperation UnwrapValuePreserving(IOperation operation, ITypeSymbol? targetType)
        {
            IOperation current = operation;
            while (true)
            {
                switch (current)
                {
                    case IParenthesizedOperation paren:
                        current = paren.Operand;
                        break;
                    case IConversionOperation conv
                        when IsValuePreservingIntegralConversion(conv.Operand.Type, conv.Type) &&
                             (targetType is null || IsValuePreservingIntegralConversion(conv.Type, targetType)):
                        current = conv.Operand;
                        break;
                    default:
                        return current;
                }
            }
        }

        static bool IsValuePreservingIntegralConversion(ITypeSymbol? sourceType, ITypeSymbol? destinationType)
        {
            if (sourceType is null || destinationType is null)
            {
                return false;
            }

            if (SymbolEqualityComparer.Default.Equals(sourceType, destinationType))
            {
                return true;
            }

            return TryGetIntegralTypeRange(sourceType, out long srcMin, out long srcMax) &&
                TryGetIntegralTypeRange(destinationType, out long dstMin, out long dstMax) &&
                dstMin <= srcMin && dstMax >= srcMax;
        }

        static bool EstablishIterationBound(
            long initialValue,
            BinaryOperatorKind comparisonOperator,
            long boundValue,
            long stepDelta,
            bool isDoWhile,
            long typeMin,
            long typeMax,
            int extraPostCheckSteps = 0)
        {
            if (stepDelta == 0)
            {
                return false;
            }

            long iterations;
            switch (comparisonOperator)
            {
                case BinaryOperatorKind.LessThan or BinaryOperatorKind.LessThanOrEqual:
                    if (stepDelta <= 0)
                    {
                        return false;
                    }

                    long upperAdjust = comparisonOperator == BinaryOperatorKind.LessThan ? 1 : 0;
                    iterations = initialValue >= boundValue + (1 - upperAdjust)
                        ? (isDoWhile ? 1 : 0)
                        : ((boundValue - initialValue - upperAdjust) / stepDelta) + 1;
                    break;

                case BinaryOperatorKind.GreaterThan or BinaryOperatorKind.GreaterThanOrEqual:
                    if (stepDelta >= 0)
                    {
                        return false;
                    }

                    long lowerAdjust = comparisonOperator == BinaryOperatorKind.GreaterThan ? 1 : 0;
                    iterations = initialValue <= boundValue - (1 - lowerAdjust)
                        ? (isDoWhile ? 1 : 0)
                        : ((initialValue - boundValue - lowerAdjust) / (-stepDelta)) + 1;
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

                    long diff = boundValue - initialValue;
                    if ((diff > 0 && stepDelta <= 0) || (diff < 0 && stepDelta >= 0))
                    {
                        return false;
                    }

                    long absDistance = Math.Abs(diff);
                    long absStep = Math.Abs(stepDelta);
                    if (absDistance % absStep != 0)
                    {
                        return false;
                    }

                    iterations = absDistance / absStep;
                    break;

                default:
                    return false;
            }

            if (iterations < 0 || iterations > MaxBoundedLoopConstant)
            {
                return false;
            }

            long terminalValue = initialValue + (iterations * stepDelta);
            long postCheckValue = terminalValue + (extraPostCheckSteps * stepDelta);
            return terminalValue >= typeMin && terminalValue <= typeMax &&
                postCheckValue >= typeMin && postCheckValue <= typeMax;
        }

        static bool IsLocalModifiedInOperation(ILocalSymbol local, IOperation root)
        {
            return EnumerateSelfAndDescendants(root).Any(op => IsDirectModificationOfLocal(op, local));
        }

        static bool IsSymbolModifiedInOperation(ISymbol symbol, IOperation root)
        {
            if (symbol is ILocalSymbol local)
            {
                return IsLocalModifiedInOperation(local, root);
            }

            foreach (IOperation op in EnumerateSelfAndDescendants(root))
            {
                switch (op)
                {
                    case IIncrementOrDecrementOperation incDec
                        when TryGetReferencedSymbol(incDec.Target, out ISymbol? s) && SymbolEqualityComparer.Default.Equals(s, symbol):
                    case IAssignmentOperation assign
                        when TryGetReferencedSymbol(assign.Target, out ISymbol? s2) && SymbolEqualityComparer.Default.Equals(s2, symbol):
                    case IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } arg
                        when TryGetReferencedSymbol(arg.Value, out ISymbol? s3) && SymbolEqualityComparer.Default.Equals(s3, symbol):
                        return true;
                }
            }

            return false;
        }

        static bool IsDirectModificationOfLocal(IOperation op, ILocalSymbol local) => op switch
        {
            IIncrementOrDecrementOperation incDec => IsLocalReference(incDec.Target, local),
            IAssignmentOperation assign => IsLocalModifiedByAssignmentTarget(assign.Target, local),
            IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } arg => IsLocalReference(arg.Value, local),
            IAddressOfOperation addr => IsLocalReference(addr.Reference, local),
            _ => false,
        };

        static bool IsLocalModifiedByAssignmentTarget(IOperation target, ILocalSymbol local)
        {
            IOperation unwrapped = Unwrap(target);
            return IsLocalReference(unwrapped, local) ||
                (unwrapped is ITupleOperation tupleOp && tupleOp.Elements.Any(el => IsLocalModifiedByAssignmentTarget(el, local)));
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

        static bool CanDefinitionReachInvocation(IOperation definitionOp, IOperation invocationOp, ILocalSymbol delegateLocal)
        {
            if (IsInsideOperation(invocationOp, definitionOp) ||
                (definitionOp.Syntax.SpanStart > invocationOp.Syntax.SpanStart && !SharesEnclosingLoop(definitionOp, invocationOp)))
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
                int startCheckIndex = defStmtIndex >= 0 && defStmtIndex < invocationStmtIndex ? defStmtIndex + 1 : 0;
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

        static bool IsOverwritingSimpleAssignmentToLocal(IOperation statement, ILocalSymbol local) => statement switch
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

        static IOperation GetEnclosingExecutableRoot(IOperation operation)
        {
            for (IOperation? current = operation; current is not null; current = current.Parent)
            {
                if (current is IAnonymousFunctionOperation or ILocalFunctionOperation)
                {
                    return current;
                }
            }

            return GetRootOperation(operation);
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

        static IEnumerable<IOperation> EnumerateExecutableOperations(IOperation root)
        {
            if (root is IConditionalOperation rootConditional &&
                rootConditional.Condition.ConstantValue is { HasValue: true, Value: bool rootCond })
            {
                IOperation? liveBranch = rootCond ? rootConditional.WhenTrue : rootConditional.WhenFalse;
                if (liveBranch is not null)
                {
                    foreach (IOperation descendant in EnumerateExecutableOperations(liveBranch))
                    {
                        yield return descendant;
                    }
                }

                yield break;
            }

            yield return root;
            foreach (IOperation child in root.ChildOperations)
            {
                if (child is IAnonymousFunctionOperation or ILocalFunctionOperation)
                {
                    continue;
                }

                foreach (IOperation descendant in EnumerateExecutableOperations(child))
                {
                    yield return descendant;
                }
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
                    case IConditionalAccessInstanceOperation conditionalInstance:
                        IOperation? resolvedReceiver = ResolveConditionalAccessReceiver(conditionalInstance);
                        if (resolvedReceiver is null || ReferenceEquals(resolvedReceiver, current))
                        {
                            return current;
                        }

                        current = resolvedReceiver;
                        break;
                    default:
                        return current;
                }
            }
        }

        static IOperation? ResolveConditionalAccessReceiver(IConditionalAccessInstanceOperation instanceOp)
        {
            for (IOperation? current = instanceOp.Parent; current is not null; current = current.Parent)
            {
                if (current is IConditionalAccessOperation conditionalAccess)
                {
                    return conditionalAccess.Operation;
                }
            }

            return null;
        }

        void ReportLoopDiagnostic(Action<Diagnostic> reportDiagnostic, Location location, string orchestrationName)
        {
            if (this.reportedLocations.TryAdd(location, 0))
            {
                reportDiagnostic(Diagnostic.Create(Rule, location, orchestrationName));
            }
        }

        void AnalyzeSyntaxSubtree(SemanticModel semanticModel, SyntaxNode rootSyntax, string orchestrationName, Action<Diagnostic> reportDiagnostic)
        {
            foreach (SyntaxNode node in rootSyntax.DescendantNodes())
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

                    case GotoStatementSyntax gotoStatement:
                        this.AnalyzeGotoStatement(semanticModel, gotoStatement, rootSyntax, orchestrationName, reportDiagnostic);
                        break;

                    case InvocationExpressionSyntax invocationSyntax:
                        this.ExplorePolymorphicOrDelegateCalleeLoops(semanticModel, invocationSyntax, orchestrationName, reportDiagnostic);
                        break;
                }
            }
        }

        void ExplorePolymorphicOrDelegateCalleeLoops(
            SemanticModel semanticModel,
            InvocationExpressionSyntax invocationSyntax,
            string orchestrationName,
            Action<Diagnostic> reportDiagnostic)
        {
            if (semanticModel.GetOperation(invocationSyntax) is not IInvocationOperation invocation)
            {
                return;
            }

            IMethodSymbol targetMethod = invocation.TargetMethod;

            if (targetMethod.MethodKind == MethodKind.DelegateInvoke && invocation.Instance is not null)
            {
                foreach ((SemanticModel targetModel, SyntaxNode targetSyntax) in this.ResolveMemberDelegateSyntaxes(invocation.Instance))
                {
                    if (this.visitedExtraSyntax.TryAdd((targetSyntax, orchestrationName), 0))
                    {
                        this.AnalyzeSyntaxSubtree(targetModel, targetSyntax, orchestrationName, reportDiagnostic);
                    }
                }
            }

            if ((targetMethod.IsAbstract || targetMethod.ContainingType?.TypeKind == TypeKind.Interface) &&
                !this.IsTaskOrchestrationContextMethod(targetMethod) &&
                !this.HasSourceDeclaration(targetMethod))
            {
                foreach ((SemanticModel implModel, MethodDeclarationSyntax implSyntax) in this.FindConcreteMethodImplementations(targetMethod))
                {
                    if (this.visitedExtraSyntax.TryAdd((implSyntax, orchestrationName), 0))
                    {
                        this.AnalyzeSyntaxSubtree(implModel, implSyntax, orchestrationName, reportDiagnostic);
                    }
                }
            }

            if (targetMethod.Name == "GetMethod" &&
                invocation.Arguments.Length > 0 &&
                invocation.Arguments[0].Value.ConstantValue is { HasValue: true, Value: string reflectedMethodName } &&
                semanticModel.GetEnclosingSymbol(invocationSyntax.SpanStart)?.ContainingType is INamedTypeSymbol containingType)
            {
                foreach (IMethodSymbol candidate in containingType.GetMembers(reflectedMethodName).OfType<IMethodSymbol>())
                {
                    foreach (MethodDeclarationSyntax syntax in candidate.GetSyntaxNodes()
                        .Where(syntax => this.Compilation.ContainsSyntaxTree(syntax.SyntaxTree)))
                    {
                        if (this.visitedExtraSyntax.TryAdd((syntax, orchestrationName), 0))
                        {
                            SemanticModel model = syntax.SyntaxTree == semanticModel.SyntaxTree
                                ? semanticModel
                                : this.Compilation.GetSemanticModel(syntax.SyntaxTree);
                            this.AnalyzeSyntaxSubtree(model, syntax, orchestrationName, reportDiagnostic);
                        }
                    }
                }
            }
        }

        void AnalyzeWhileStatement(SemanticModel semanticModel, WhileStatementSyntax whileStatement, string orchestrationName, Action<Diagnostic> reportDiagnostic)
        {
            if (semanticModel.GetOperation(whileStatement) is IWhileLoopOperation { Body: not null } whileLoop &&
                !IsBoundedLoop(semanticModel, whileLoop.Condition, whileLoop) &&
                this.HasUnboundedHistoryGrowth(semanticModel, [whileLoop.Condition, whileLoop.Body]))
            {
                this.ReportLoopDiagnostic(reportDiagnostic, whileStatement.WhileKeyword.GetLocation(), orchestrationName);
            }
        }

        void AnalyzeDoStatement(SemanticModel semanticModel, DoStatementSyntax doStatement, string orchestrationName, Action<Diagnostic> reportDiagnostic)
        {
            if (semanticModel.GetOperation(doStatement) is IWhileLoopOperation { Body: not null } doLoop &&
                !IsBoundedLoop(semanticModel, doLoop.Condition, doLoop) &&
                this.HasUnboundedHistoryGrowth(semanticModel, [doLoop.Body, doLoop.Condition]))
            {
                this.ReportLoopDiagnostic(reportDiagnostic, doStatement.DoKeyword.GetLocation(), orchestrationName);
            }
        }

        void AnalyzeForStatement(SemanticModel semanticModel, ForStatementSyntax forStatement, string orchestrationName, Action<Diagnostic> reportDiagnostic)
        {
            if (semanticModel.GetOperation(forStatement) is IForLoopOperation { Body: not null } forLoop &&
                !IsBoundedLoop(semanticModel, forLoop.Condition, forLoop) &&
                this.HasUnboundedHistoryGrowth(semanticModel, [forLoop.Condition, forLoop.Body, .. forLoop.AtLoopBottom]))
            {
                this.ReportLoopDiagnostic(reportDiagnostic, forStatement.ForKeyword.GetLocation(), orchestrationName);
            }
        }

        void AnalyzeGotoStatement(
            SemanticModel semanticModel,
            GotoStatementSyntax gotoStatement,
            SyntaxNode enclosingRoot,
            string orchestrationName,
            Action<Diagnostic> reportDiagnostic)
        {
            if (!gotoStatement.IsKind(SyntaxKind.GotoStatement) ||
                gotoStatement.Expression is not IdentifierNameSyntax labelId)
            {
                return;
            }

            LabeledStatementSyntax? targetLabel = enclosingRoot.DescendantNodes()
                .OfType<LabeledStatementSyntax>()
                .FirstOrDefault(l => string.Equals(l.Identifier.ValueText, labelId.Identifier.ValueText, StringComparison.Ordinal));

            if (targetLabel is null || targetLabel.SpanStart >= gotoStatement.SpanStart ||
                targetLabel.Parent is not BlockSyntax enclosingBlock)
            {
                return;
            }

            IEnumerable<IOperation?> spanOperations = enclosingBlock.Statements
                .Where(stmt => stmt.Span.End > targetLabel.SpanStart && stmt.SpanStart <= gotoStatement.Span.End)
                .Select(stmt => semanticModel.GetOperation(stmt));

            if (this.HasUnboundedHistoryGrowth(semanticModel, spanOperations))
            {
                this.ReportLoopDiagnostic(reportDiagnostic, gotoStatement.GotoKeyword.GetLocation(), orchestrationName);
            }
        }

        bool HasUnboundedHistoryGrowth(SemanticModel semanticModel, IEnumerable<IOperation?> loopOperations)
        {
            bool hasHistoryGrowingCall = false;
            bool hasContinueAsNew = false;
            HashSet<IMethodSymbol> visitedMethods = new(SymbolEqualityComparer.Default);
            HashSet<ISymbol> visitedDelegates = new(SymbolEqualityComparer.Default);

            foreach (IOperation? operation in loopOperations)
            {
                if (operation is null)
                {
                    continue;
                }

                this.InspectOperation(semanticModel, operation, visitedMethods, visitedDelegates, ref hasHistoryGrowingCall, ref hasContinueAsNew);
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
            HashSet<ISymbol> visitedDelegates,
            ref bool hasHistoryGrowingCall,
            ref bool hasContinueAsNew)
        {
            if (operation is IConditionalOperation conditional &&
                conditional.Condition.ConstantValue is { HasValue: true, Value: bool constCond })
            {
                IOperation? liveBranch = constCond ? conditional.WhenTrue : conditional.WhenFalse;
                if (liveBranch is not null)
                {
                    this.InspectOperation(semanticModel, liveBranch, visitedMethods, visitedDelegates, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                }

                return;
            }

            if (operation is IInvocationOperation invocation)
            {
                this.InspectInvocation(semanticModel, invocation, visitedMethods, visitedDelegates, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                if (hasHistoryGrowingCall && hasContinueAsNew)
                {
                    return;
                }
            }

            this.InspectOperationTree(semanticModel, operation, visitedMethods, visitedDelegates, ref hasHistoryGrowingCall, ref hasContinueAsNew);
        }

        void InspectOperationTree(
            SemanticModel semanticModel,
            IOperation rootOperation,
            HashSet<IMethodSymbol> visitedMethods,
            HashSet<ISymbol> visitedDelegates,
            ref bool hasHistoryGrowingCall,
            ref bool hasContinueAsNew)
        {
            foreach (IOperation child in rootOperation.ChildOperations)
            {
                if (child is IAnonymousFunctionOperation or ILocalFunctionOperation)
                {
                    continue;
                }

                if (child is IConditionalOperation conditional &&
                    conditional.Condition.ConstantValue is { HasValue: true, Value: bool constCond })
                {
                    IOperation? liveBranch = constCond ? conditional.WhenTrue : conditional.WhenFalse;
                    if (liveBranch is not null)
                    {
                        this.InspectOperation(semanticModel, liveBranch, visitedMethods, visitedDelegates, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                    }

                    if (hasHistoryGrowingCall && hasContinueAsNew)
                    {
                        return;
                    }

                    continue;
                }

                if (child is IInvocationOperation invocation)
                {
                    this.InspectInvocation(semanticModel, invocation, visitedMethods, visitedDelegates, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                }

                if (hasHistoryGrowingCall && hasContinueAsNew)
                {
                    return;
                }

                this.InspectOperationTree(semanticModel, child, visitedMethods, visitedDelegates, ref hasHistoryGrowingCall, ref hasContinueAsNew);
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
            HashSet<ISymbol> visitedDelegates,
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
                this.InspectDelegateTarget(semanticModel, invocation.Instance, visitedMethods, visitedDelegates, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                if (hasHistoryGrowingCall && hasContinueAsNew)
                {
                    return;
                }
            }

            bool targetHasSourceBody = this.HasSourceDeclaration(targetMethod);
            foreach (IArgumentOperation argument in invocation.Arguments)
            {
                DelegateParameterUsage usage = targetHasSourceBody
                    ? this.GetDelegateParameterUsage(semanticModel, targetMethod, argument.Parameter, new HashSet<IParameterSymbol>(SymbolEqualityComparer.Default))
                    : (this.IsConsumingExternalDelegateInvocation(invocation) ? DelegateParameterUsage.PassedToExternalMethod : DelegateParameterUsage.None);

                if (usage == DelegateParameterUsage.DirectlyInvoked)
                {
                    this.InspectDelegateTarget(semanticModel, argument.Value, visitedMethods, visitedDelegates, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                }
                else if (usage == DelegateParameterUsage.PassedToExternalMethod)
                {
                    bool ignoredContinueAsNew = false;
                    HashSet<IMethodSymbol> speculativeMethods = new(visitedMethods, SymbolEqualityComparer.Default);
                    HashSet<ISymbol> speculativeDelegates = new(visitedDelegates, SymbolEqualityComparer.Default);
                    this.InspectDelegateTarget(semanticModel, argument.Value, speculativeMethods, speculativeDelegates, ref hasHistoryGrowingCall, ref ignoredContinueAsNew);
                }

                if (hasHistoryGrowingCall && hasContinueAsNew)
                {
                    return;
                }
            }

            this.InspectMethodSymbol(semanticModel, targetMethod, visitedMethods, visitedDelegates, ref hasHistoryGrowingCall, ref hasContinueAsNew);
        }

        bool IsConsumingExternalDelegateInvocation(IInvocationOperation invocation)
        {
            string methodName = invocation.TargetMethod.Name;
            if (methodName is ("Select" or "SelectMany" or "Where"))
            {
                return this.IsDeferredQueryMaterialized(invocation);
            }

            return methodName is (
                "ForEach" or
                "ForEachAsync" or
                "Run" or
                "StartNew" or
                "All" or
                "Any" or
                "Count" or
                "LongCount" or
                "First" or
                "FirstOrDefault" or
                "Single" or
                "SingleOrDefault" or
                "Last" or
                "LastOrDefault" or
                "Aggregate" or
                "Sum" or
                "Min" or
                "Max" or
                "ToDictionary" or
                "ToLookup");
        }

        bool IsDeferredQueryMaterialized(IOperation queryOperation)
        {
            IOperation? current = queryOperation;
            while (current?.Parent is not null)
            {
                IOperation parent = current.Parent;
                switch (parent)
                {
                    case IConversionOperation or IParenthesizedOperation or IArgumentOperation or IAwaitOperation:
                        current = parent;
                        continue;

                    case IForEachLoopOperation forEach when IsInsideOperation(queryOperation, forEach.Collection):
                        return true;

                    case IReturnOperation:
                        return true;

                    case IInvocationOperation parentCall:
                        string parentMethodName = parentCall.TargetMethod.Name;
                        if (parentMethodName is (
                            "Select" or
                            "SelectMany" or
                            "Where" or
                            "OrderBy" or
                            "OrderByDescending" or
                            "ThenBy" or
                            "ThenByDescending" or
                            "Take" or
                            "Skip" or
                            "Distinct" or
                            "Reverse" or
                            "Concat" or
                            "Union"))
                        {
                            current = parentCall;
                            continue;
                        }

                        if (parentMethodName is (
                            "WhenAll" or
                            "WhenAny" or
                            "ToList" or
                            "ToArray" or
                            "ToHashSet" or
                            "ToDictionary" or
                            "ToLookup" or
                            "ToImmutableArray" or
                            "ToImmutableList" or
                            "Count" or
                            "LongCount" or
                            "Any" or
                            "All" or
                            "First" or
                            "FirstOrDefault" or
                            "Single" or
                            "SingleOrDefault" or
                            "Last" or
                            "LastOrDefault" or
                            "ElementAt" or
                            "Aggregate" or
                            "Sum" or
                            "Min" or
                            "Max" or
                            "ForEach"))
                        {
                            return true;
                        }

                        return this.HasSourceDeclaration(parentCall.TargetMethod);

                    default:
                        return false;
                }
            }

            return false;
        }

        void InspectDelegateTarget(
            SemanticModel semanticModel,
            IOperation candidate,
            HashSet<IMethodSymbol> visitedMethods,
            HashSet<ISymbol> visitedDelegates,
            ref bool hasHistoryGrowingCall,
            ref bool hasContinueAsNew)
        {
            IOperation unwrapped = UnwrapDelegate(candidate);
            switch (unwrapped)
            {
                case IAnonymousFunctionOperation anonymousFunction:
                    this.InspectOperation(semanticModel, anonymousFunction.Body, visitedMethods, visitedDelegates, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                    break;

                case IMethodReferenceOperation methodReference:
                    if (methodReference.Method.IsEqualTo(this.KnownTypeSymbols.TaskOrchestrationContext, "ContinueAsNew"))
                    {
                        hasContinueAsNew = true;
                    }
                    else if (this.IsHistoryGrowingContextMethod(methodReference.Method))
                    {
                        hasHistoryGrowingCall = true;
                    }
                    else
                    {
                        this.InspectMethodSymbol(semanticModel, methodReference.Method, visitedMethods, visitedDelegates, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                    }

                    break;

                case ILocalReferenceOperation localReference
                    when localReference.Local.Type?.TypeKind == TypeKind.Delegate &&
                         visitedDelegates.Add(localReference.Local):
                    try
                    {
                        this.InspectDelegateLocalAssignments(semanticModel, localReference.Local, localReference, visitedMethods, visitedDelegates, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                    }
                    finally
                    {
                        visitedDelegates.Remove(localReference.Local);
                    }

                    break;

                case IFieldReferenceOperation { Field: { Type.TypeKind: TypeKind.Delegate } field }
                    when visitedDelegates.Add(field.OriginalDefinition):
                    try
                    {
                        this.InspectMemberDelegateSyntaxes(unwrapped, visitedMethods, visitedDelegates, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                    }
                    finally
                    {
                        visitedDelegates.Remove(field.OriginalDefinition);
                    }

                    break;

                case IPropertyReferenceOperation { Property: { Type.TypeKind: TypeKind.Delegate } property }
                    when visitedDelegates.Add(property.OriginalDefinition):
                    try
                    {
                        this.InspectMemberDelegateSyntaxes(unwrapped, visitedMethods, visitedDelegates, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                    }
                    finally
                    {
                        visitedDelegates.Remove(property.OriginalDefinition);
                    }

                    break;

                case IConditionalOperation conditional:
                    this.InspectDelegateTarget(semanticModel, conditional.WhenTrue, visitedMethods, visitedDelegates, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                    if (!(hasHistoryGrowingCall && hasContinueAsNew) && conditional.WhenFalse is not null)
                    {
                        this.InspectDelegateTarget(semanticModel, conditional.WhenFalse, visitedMethods, visitedDelegates, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                    }

                    break;

                case ICoalesceOperation coalesce:
                    this.InspectDelegateTarget(semanticModel, coalesce.Value, visitedMethods, visitedDelegates, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                    if (!(hasHistoryGrowingCall && hasContinueAsNew))
                    {
                        this.InspectDelegateTarget(semanticModel, coalesce.WhenNull, visitedMethods, visitedDelegates, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                    }

                    break;
            }
        }

        void InspectMemberDelegateSyntaxes(
            IOperation memberReference,
            HashSet<IMethodSymbol> visitedMethods,
            HashSet<ISymbol> visitedDelegates,
            ref bool hasHistoryGrowingCall,
            ref bool hasContinueAsNew)
        {
            foreach ((SemanticModel memberModel, SyntaxNode initSyntax) in this.ResolveMemberDelegateSyntaxes(memberReference))
            {
                if (memberModel.GetOperation(initSyntax) is IOperation initOp)
                {
                    this.InspectDelegateTarget(memberModel, initOp, visitedMethods, visitedDelegates, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                }

                if (hasHistoryGrowingCall && hasContinueAsNew)
                {
                    return;
                }
            }
        }

        void InspectDelegateLocalAssignments(
            SemanticModel semanticModel,
            ILocalSymbol delegateLocal,
            IOperation contextOperation,
            HashSet<IMethodSymbol> visitedMethods,
            HashSet<ISymbol> visitedDelegates,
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
                if (declModel.GetOperation(declarator) is IOperation declaratorOp &&
                    declModel.GetOperation(declarator.Initializer!.Value) is IOperation initOp &&
                    CanDefinitionReachInvocation(declaratorOp, contextOperation, delegateLocal))
                {
                    this.InspectDelegateTarget(declModel, initOp, visitedMethods, visitedDelegates, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                    if (hasHistoryGrowingCall && hasContinueAsNew)
                    {
                        return;
                    }
                }
            }

            IOperation enclosingFunctionRoot = GetEnclosingExecutableRoot(contextOperation);
            foreach (ISimpleAssignmentOperation assign in EnumerateExecutableOperations(enclosingFunctionRoot)
                .OfType<ISimpleAssignmentOperation>()
                .Where(assign => IsLocalReference(assign.Target, delegateLocal) &&
                                 CanDefinitionReachInvocation(assign, contextOperation, delegateLocal)))
            {
                this.InspectDelegateTarget(semanticModel, assign.Value, visitedMethods, visitedDelegates, ref hasHistoryGrowingCall, ref hasContinueAsNew);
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
                .Any(syntax =>
                    this.Compilation.ContainsSyntaxTree(syntax.SyntaxTree) &&
                    (syntax is LocalFunctionStatementSyntax { Body: not null } ||
                     syntax is LocalFunctionStatementSyntax { ExpressionBody: not null } ||
                     syntax is MethodDeclarationSyntax { Body: not null } ||
                     syntax is MethodDeclarationSyntax { ExpressionBody: not null }));
        }

        DelegateParameterUsage GetDelegateParameterUsage(
            SemanticModel semanticModel,
            IMethodSymbol methodSymbol,
            IParameterSymbol? parameter,
            HashSet<IParameterSymbol> visitedParameters)
        {
            if (parameter is null || parameter.Type.TypeKind != TypeKind.Delegate)
            {
                return DelegateParameterUsage.None;
            }

            IParameterSymbol originalParameter = parameter.OriginalDefinition;
            if (!visitedParameters.Add(originalParameter))
            {
                return DelegateParameterUsage.None;
            }

            DelegateParameterUsage maxUsage = DelegateParameterUsage.None;

            foreach (SyntaxNode syntax in methodSymbol.OriginalDefinition.DeclaringSyntaxReferences
                .Select(syntaxRef => syntaxRef.GetSyntax())
                .Where(syntax => syntax is (MethodDeclarationSyntax or LocalFunctionStatementSyntax) &&
                                 this.Compilation.ContainsSyntaxTree(syntax.SyntaxTree)))
            {
                SemanticModel calleeModel = semanticModel.SyntaxTree == syntax.SyntaxTree
                    ? semanticModel
                    : this.Compilation.GetSemanticModel(syntax.SyntaxTree);
                if (calleeModel.GetOperation(syntax) is not IOperation calleeOperation)
                {
                    continue;
                }

                foreach (IInvocationOperation call in EnumerateExecutableOperations(calleeOperation).OfType<IInvocationOperation>())
                {
                    if (call.TargetMethod.MethodKind == MethodKind.DelegateInvoke &&
                        call.Instance is not null &&
                        ReferencesParameter(call.Instance, originalParameter))
                    {
                        return DelegateParameterUsage.DirectlyInvoked;
                    }

                    foreach (IArgumentOperation forwardedArg in call.Arguments
                        .Where(arg => ReferencesParameter(arg.Value, originalParameter)))
                    {
                        if (this.HasSourceDeclaration(call.TargetMethod))
                        {
                            DelegateParameterUsage forwardedUsage = this.GetDelegateParameterUsage(calleeModel, call.TargetMethod, forwardedArg.Parameter, visitedParameters);
                            if (forwardedUsage == DelegateParameterUsage.DirectlyInvoked)
                            {
                                return DelegateParameterUsage.DirectlyInvoked;
                            }

                            if (forwardedUsage > maxUsage)
                            {
                                maxUsage = forwardedUsage;
                            }
                        }
                        else if (this.IsConsumingExternalDelegateInvocation(call))
                        {
                            maxUsage = DelegateParameterUsage.PassedToExternalMethod;
                        }
                    }
                }
            }

            return maxUsage;
        }

        void InspectMethodSymbol(
            SemanticModel semanticModel,
            IMethodSymbol targetMethod,
            HashSet<IMethodSymbol> visitedMethods,
            HashSet<ISymbol> visitedDelegates,
            ref bool hasHistoryGrowingCall,
            ref bool hasContinueAsNew)
        {
            IMethodSymbol methodDefinition = targetMethod.OriginalDefinition;
            if (!visitedMethods.Add(methodDefinition))
            {
                return;
            }

            bool foundBody = false;
            foreach (SyntaxNode syntax in methodDefinition.DeclaringSyntaxReferences
                .Select(syntaxRef => syntaxRef.GetSyntax())
                .Where(syntax => syntax is (MethodDeclarationSyntax or LocalFunctionStatementSyntax) &&
                                 this.Compilation.ContainsSyntaxTree(syntax.SyntaxTree) &&
                                 syntax is not MethodDeclarationSyntax { Body: null, ExpressionBody: null }))
            {
                foundBody = true;
                SemanticModel calleeModel = semanticModel.SyntaxTree == syntax.SyntaxTree
                    ? semanticModel
                    : this.Compilation.GetSemanticModel(syntax.SyntaxTree);

                if (calleeModel.GetOperation(syntax) is IOperation calleeOperation)
                {
                    this.InspectOperationTree(calleeModel, calleeOperation, visitedMethods, visitedDelegates, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                }

                if (hasHistoryGrowingCall && hasContinueAsNew)
                {
                    return;
                }
            }

            if (!foundBody &&
                !this.IsTaskOrchestrationContextMethod(methodDefinition) &&
                (methodDefinition.IsAbstract || methodDefinition.ContainingType?.TypeKind == TypeKind.Interface))
            {
                foreach ((SemanticModel implModel, MethodDeclarationSyntax implSyntax) in this.FindConcreteMethodImplementations(methodDefinition))
                {
                    if (implModel.GetOperation(implSyntax) is IOperation implOperation)
                    {
                        this.InspectOperationTree(implModel, implOperation, visitedMethods, visitedDelegates, ref hasHistoryGrowingCall, ref hasContinueAsNew);
                    }

                    if (hasHistoryGrowingCall && hasContinueAsNew)
                    {
                        return;
                    }
                }
            }
        }

        IEnumerable<(SemanticModel Model, MethodDeclarationSyntax Syntax)> FindConcreteMethodImplementations(IMethodSymbol abstractOrInterfaceMethod)
        {
            if (this.IsTaskOrchestrationContextMethod(abstractOrInterfaceMethod) ||
                abstractOrInterfaceMethod.ContainingType is not INamedTypeSymbol containingType)
            {
                yield break;
            }

            foreach (SyntaxTree tree in this.Compilation.SyntaxTrees)
            {
                SemanticModel model = this.Compilation.GetSemanticModel(tree);
                foreach (ClassDeclarationSyntax classDecl in tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>())
                {
                    if (model.GetDeclaredSymbol(classDecl) is not INamedTypeSymbol classSymbol || classSymbol.IsAbstract)
                    {
                        continue;
                    }

                    IMethodSymbol? implMethod = null;
                    if (containingType.TypeKind == TypeKind.Interface &&
                        classSymbol.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, containingType.OriginalDefinition)))
                    {
                        implMethod = classSymbol.FindImplementationForInterfaceMember(abstractOrInterfaceMethod) as IMethodSymbol;
                    }
                    else if (classSymbol.BaseTypeIsConstructedFrom(containingType.OriginalDefinition))
                    {
                        implMethod = classSymbol.GetOverridenMethod(abstractOrInterfaceMethod);
                    }

                    if (implMethod is null)
                    {
                        continue;
                    }

                    foreach (MethodDeclarationSyntax methodSyntax in implMethod.GetSyntaxNodes()
                        .Where(methodSyntax => this.Compilation.ContainsSyntaxTree(methodSyntax.SyntaxTree)))
                    {
                        SemanticModel methodModel = methodSyntax.SyntaxTree == tree ? model : this.Compilation.GetSemanticModel(methodSyntax.SyntaxTree);
                        yield return (methodModel, methodSyntax);
                    }
                }
            }
        }

        IEnumerable<(SemanticModel Model, SyntaxNode Syntax)> ResolveMemberDelegateSyntaxes(IOperation instance)
        {
            ISymbol? memberSymbol = Unwrap(instance) switch
            {
                IFieldReferenceOperation fieldRef => fieldRef.Field,
                IPropertyReferenceOperation propRef => propRef.Property,
                _ => null,
            };

            if (memberSymbol is null)
            {
                yield break;
            }

            foreach (SyntaxNode syntax in memberSymbol.DeclaringSyntaxReferences
                .Select(syntaxRef => syntaxRef.GetSyntax())
                .Where(syntax => this.Compilation.ContainsSyntaxTree(syntax.SyntaxTree)))
            {
                SemanticModel model = this.Compilation.GetSemanticModel(syntax.SyntaxTree);
                switch (syntax)
                {
                    case VariableDeclaratorSyntax { Initializer.Value: ExpressionSyntax initExpr }:
                        yield return (model, initExpr);
                        break;
                    case PropertyDeclarationSyntax { Initializer.Value: ExpressionSyntax propInit }:
                        yield return (model, propInit);
                        break;
                    case PropertyDeclarationSyntax { ExpressionBody.Expression: ExpressionSyntax exprBody }:
                        yield return (model, exprBody);
                        break;
                }
            }
        }

        bool IsTaskOrchestrationContextMethod(IMethodSymbol targetMethod)
        {
            return SymbolEqualityComparer.Default.Equals(targetMethod.ContainingType, this.KnownTypeSymbols.TaskOrchestrationContext) ||
                SymbolEqualityComparer.Default.Equals(targetMethod.ContainingType?.OriginalDefinition, this.KnownTypeSymbols.TaskOrchestrationContext);
        }

        bool IsHistoryGrowingContextMethod(IMethodSymbol targetMethod)
        {
            return this.IsTaskOrchestrationContextMethod(targetMethod) && targetMethod.Name is not (
                "ContinueAsNew" or
                "CreateReplaySafeLogger" or
                "GetInput" or
                "NewGuid" or
                "SetCustomStatus" or
                "CompareVersionTo");
        }
    }
}
