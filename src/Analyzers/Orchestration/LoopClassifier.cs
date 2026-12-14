// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Microsoft.DurableTask.Analyzers.Orchestration;

/// <summary>Classifies common orchestration loops without trying to prove termination.</summary>
/// <remarks>
/// <para>
/// <see cref="Result.Bounded"/> covers familiar patterns such as retry counters,
/// collection drains and monitors with a deadline. It does not guarantee small histories.
/// </para>
/// <para>
/// Only <see cref="Result.PotentiallyUnbounded"/> loops are candidates for DURABLE0011.
/// The caller also checks for durable work and the absence of <c>ContinueAsNew</c>.
/// We leave unfamiliar conditions <see cref="Result.Unknown"/> to avoid noisy warnings,
/// unless evaluating the condition itself schedules durable work.
/// </para>
/// </remarks>
static class LoopClassifier
{
    const int MaxBoundedLoopConstant = 1000;

    internal enum Result
    {
        Unknown,
        Bounded,
        PotentiallyUnbounded,
    }

    internal static Result Classify(ILoopOperation loop, IOperation? condition, bool durablePredicate, KnownTypeSymbols symbols)
    {
        if (condition?.ConstantValue is { HasValue: true, Value: false } || HasCounterExit(loop))
        {
            return Result.Bounded;
        }

        // Even an empty loop can grow history: while (!await PollAsync(context)).
        Result result = ClassifyCondition(loop, condition, symbols);
        return result == Result.Unknown && durablePredicate ? Result.PotentiallyUnbounded : result;
    }

    static Result ClassifyCondition(ILoopOperation loop, IOperation? condition, KnownTypeSymbols symbols)
    {
        switch (condition)
        {
            case null:
            case { ConstantValue: { HasValue: true, Value: true } }:
            case ILocalReferenceOperation or IParameterReferenceOperation or IPropertyReferenceOperation or IFieldReferenceOperation:
            case IIsPatternOperation:
                return Result.PotentiallyUnbounded;
            case IInvocationOperation any when any.TargetMethod.Name == "Any" &&
                any.TargetMethod.ContainingType?.ToDisplayString() == "System.Linq.Enumerable" && any.Arguments.Length == 1:
                return Symbol(any.Arguments[0].Value) is ISymbol source && Drains(loop, source)
                    ? Result.Bounded
                    : Result.PotentiallyUnbounded;
            case IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } not:
                return ClassifyCondition(loop, not.Operand, symbols) == Result.Unknown ? Result.Unknown : Result.PotentiallyUnbounded;
            case IBinaryOperation binary:
                if (binary.OperatorKind is BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr)
                {
                    Result left = ClassifyCondition(loop, binary.LeftOperand, symbols);
                    Result right = ClassifyCondition(loop, binary.RightOperand, symbols);

                    // A retry cap stops "retry < 3 && !done". With ||, !done can
                    // keep the loop running after the cap is reached.
                    if (binary.OperatorKind == BinaryOperatorKind.ConditionalAnd && (left == Result.Bounded || right == Result.Bounded))
                    {
                        return Result.Bounded;
                    }

                    if (binary.OperatorKind == BinaryOperatorKind.ConditionalOr && IsBoundedFanOut(loop, binary))
                    {
                        return Result.Bounded;
                    }

                    return left == Result.PotentiallyUnbounded || right == Result.PotentiallyUnbounded
                        ? Result.PotentiallyUnbounded
                        : Result.Unknown;
                }

                if (IsBoundedCounter(loop, binary) || IsDeadline(loop, binary, symbols) ||
                    (DrainTarget(binary) is ISymbol collection && Drains(loop, collection)))
                {
                    return Result.Bounded;
                }

                bool comparison = binary.OperatorKind is BinaryOperatorKind.LessThan or BinaryOperatorKind.LessThanOrEqual or
                    BinaryOperatorKind.GreaterThan or BinaryOperatorKind.GreaterThanOrEqual or BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals;
                return comparison ? Result.PotentiallyUnbounded : Result.Unknown;
            default:
                return Result.Unknown;
        }
    }

    static ISymbol? Symbol(IOperation? operation) => operation switch
    {
        ILocalReferenceOperation local => local.Local,
        IParameterReferenceOperation parameter => parameter.Parameter,
        IFieldReferenceOperation field => field.Field,
        IConversionOperation { IsImplicit: true } conversion => Symbol(conversion.Operand),
        _ => null,
    };

    static bool RefersTo(IOperation? operation, ISymbol symbol) => SymbolEqualityComparer.Default.Equals(Symbol(operation), symbol);

    static bool Writes(IOperation operation, ISymbol symbol) => operation switch
    {
        IAssignmentOperation assignment => RefersTo(assignment.Target, symbol),
        IIncrementOrDecrementOperation increment => RefersTo(increment.Target, symbol),
        IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } argument => RefersTo(argument.Value, symbol),
        _ => false,
    };

    static bool IsStableLocal(ILoopOperation loop, ILocalSymbol local)
    {
        IOperation root = loop;
        while (root.Parent != null)
        {
            root = root.Parent;
        }

        return !root.Descendants().Any(op => op.Syntax.SpanStart < loop.Syntax.Span.End && Writes(op, local));
    }

    static bool IsUnconditional(IOperation operation, ILoopOperation loop)
    {
        if (loop is IForLoopOperation forLoop && forLoop.Before.Any(before => before.Syntax.Span.Contains(operation.Syntax.Span)))
        {
            return false;
        }

        for (IOperation? parent = operation.Parent; parent != loop; parent = parent.Parent)
        {
            if (parent is not (IBlockOperation or IExpressionStatementOperation or IVariableDeclarationGroupOperation or
                IVariableDeclarationOperation or IVariableDeclaratorOperation or IVariableInitializerOperation or
                IArgumentOperation or IInvocationOperation or IAwaitOperation or IConversionOperation or
                IPropertyReferenceOperation or IArrayElementReferenceOperation or ISimpleAssignmentOperation))
            {
                return false;
            }
        }

        return !loop.Body.Syntax.Span.Contains(operation.Syntax.Span) ||
            !loop.Body.Descendants().OfType<IBranchOperation>().Any(branch =>
                branch.BranchKind == BranchKind.Continue && branch.Syntax.SpanStart < operation.Syntax.SpanStart &&
                SymbolEqualityComparer.Default.Equals(branch.Target, loop.ContinueLabel));
    }

    static bool HasCounterExit(ILoopOperation loop)
    {
        if (loop.Body is not IBlockOperation body)
        {
            return false;
        }

        foreach (IConditionalOperation guard in body.Operations.OfType<IConditionalOperation>())
        {
            IOperation exit = guard.WhenTrue is IBlockOperation { Operations.Length: 1 } block ? block.Operations[0] : guard.WhenTrue;
            if (exit is IBranchOperation { BranchKind: BranchKind.Break } or IReturnOperation &&
                guard.Condition is IBinaryOperation comparison && IsUnconditional(guard, loop) &&
                IsBoundedCounter(loop, comparison, exitGuard: true))
            {
                return true;
            }
        }

        return false;
    }

    static bool IsBoundedCounter(ILoopOperation loop, IBinaryOperation comparison, bool exitGuard = false)
    {
        IOperation counter = comparison.LeftOperand;
        if (counter is IIncrementOrDecrementOperation { IsPostfix: true } postfix)
        {
            counter = postfix.Target;
        }

        // Do not peel casts, trust a field as a step, or assume narrower counters fit.
        if (counter is not ILocalReferenceOperation { Local.Type.SpecialType: SpecialType.System_Int32 } reference ||
            reference.Local.DeclaringSyntaxReferences.Any(declaration => loop.Body.Syntax.Span.Contains(declaration.Span)) ||
            comparison.OperatorMethod != null || !IsStableLimit(loop, comparison.RightOperand))
        {
            return false;
        }

        // Inclusive comparisons need space for one final step past the limit.
        bool inclusive = !exitGuard && comparison.RightOperand.ConstantValue.HasValue;
        bool ascending = comparison.OperatorKind == (exitGuard ? BinaryOperatorKind.GreaterThanOrEqual : BinaryOperatorKind.LessThan) ||
            (inclusive && comparison.OperatorKind == BinaryOperatorKind.LessThanOrEqual);
        bool descending = comparison.OperatorKind == (exitGuard ? BinaryOperatorKind.LessThanOrEqual : BinaryOperatorKind.GreaterThan) ||
            (inclusive && comparison.OperatorKind == BinaryOperatorKind.GreaterThanOrEqual);
        if (!ascending && !descending)
        {
            return false;
        }

        IOperation[] writes = CounterWrites(loop, reference.Local).Take(2).ToArray();
        if (writes.Length != 1 || (writes[0] != comparison.LeftOperand && !IsUnconditional(writes[0], loop)))
        {
            return false;
        }

        return writes[0] switch
        {
            IIncrementOrDecrementOperation step => step.Kind == (ascending ? OperationKind.Increment : OperationKind.Decrement),
            ICompoundAssignmentOperation { Value.ConstantValue: { HasValue: true, Value: 1 } } step =>
                step.OperatorKind == (ascending ? BinaryOperatorKind.Add : BinaryOperatorKind.Subtract),
            _ => false,
        };
    }

    static IEnumerable<IOperation> CounterWrites(ILoopOperation loop, ILocalSymbol counter)
    {
        // Initializers run once. A local function, however, can reset a captured
        // counter even when its declaration is outside the repeated portion.
        Stack<IOperation> pending = new();
        foreach (IOperation part in loop.ChildOperations)
        {
            if (loop is not IForLoopOperation forLoop || !forLoop.Before.Contains(part))
            {
                pending.Push(part);
            }
        }

        HashSet<IMethodSymbol>? visited = null;
        while (pending.Count > 0)
        {
            IOperation op = pending.Pop();
            if (op is ILocalFunctionOperation)
            {
                continue;
            }

            if (Writes(op, counter))
            {
                yield return op;
            }

            if (op is IInvocationOperation { TargetMethod.MethodKind: MethodKind.LocalFunction } call)
            {
                IMethodSymbol method = call.TargetMethod.OriginalDefinition;
                visited ??= new(SymbolEqualityComparer.Default);
                if (visited.Add(method) && method.DeclaringSyntaxReferences.FirstOrDefault() is SyntaxReference declaration &&
                    call.SemanticModel?.GetOperation(declaration.GetSyntax()) is ILocalFunctionOperation { Body: IBlockOperation body })
                {
                    pending.Push(body);
                }
            }

            foreach (IOperation child in op.ChildOperations)
            {
                pending.Push(child);
            }
        }
    }

    // A stable runtime limit need not be small. MaxBoundedLoopConstant filters
    // constant bounds, not the number of iterations or the size of the history.
    static bool IsStableLimit(ILoopOperation loop, IOperation limit)
    {
        if (limit.Type?.SpecialType != SpecialType.System_Int32)
        {
            return false;
        }

        return limit switch
        {
            { ConstantValue: { HasValue: true, Value: int value } } => value is >= -MaxBoundedLoopConstant and <= MaxBoundedLoopConstant,
            ILocalReferenceOperation local => IsStableLocal(loop, local.Local),
            IParameterReferenceOperation parameter => !loop.Descendants().Any(op => Writes(op, parameter.Parameter)),
            IFieldReferenceOperation { Field.IsReadOnly: true, Instance: null or IInstanceReferenceOperation } => true,
            IPropertyReferenceOperation property when Symbol(property.Instance) is ISymbol collection =>
                ((property.Property.Name == "Length" && property.Instance?.Type is IArrayTypeSymbol) ||
                 (property.Property.Name == "Count" && property.Instance?.Type?.OriginalDefinition.ToDisplayString() == "System.Collections.Generic.List<T>")) &&
                !loop.Descendants().Any(op => Writes(op, collection) ||
                    (op is IInvocationOperation call && RefersTo(call.Instance, collection))),
            _ => false,
        };
    }

    static bool IsDeadline(ILoopOperation loop, IBinaryOperation comparison, KnownTypeSymbols symbols)
    {
        return comparison.OperatorKind == BinaryOperatorKind.LessThan &&
            comparison.LeftOperand is IPropertyReferenceOperation { Property.Name: "CurrentUtcDateTime" } clock &&
            SymbolEqualityComparer.Default.Equals(clock.Property.ContainingType, symbols.TaskOrchestrationContext) &&
            comparison.RightOperand is ILocalReferenceOperation deadline && IsStableLocal(loop, deadline.Local) &&
            loop.Body.Descendants().OfType<IAwaitOperation>().Any(step =>
                step.Operation is IInvocationOperation timer && timer.TargetMethod.IsEqualTo(symbols.TaskOrchestrationContext, "CreateTimer") &&
                IsUnconditional(step, loop));
    }

    static ISymbol? DrainTarget(IOperation condition)
    {
        if (condition is IBinaryOperation { LeftOperand: IPropertyReferenceOperation { Property.Name: "Count" } count } comparison &&
            comparison.RightOperand.ConstantValue is { HasValue: true, Value: int value } &&
            (comparison.OperatorKind, value) is (BinaryOperatorKind.GreaterThan or BinaryOperatorKind.NotEquals, 0) or (BinaryOperatorKind.GreaterThanOrEqual, 1))
        {
            return Symbol(count.Instance);
        }

        return null;
    }

    static bool Drains(ILoopOperation loop, ISymbol collection, ILoopOperation? fill = null)
    {
        bool drains = false;
        bool adds = false;
        foreach (IOperation operation in loop.Descendants())
        {
            if (Writes(operation, collection))
            {
                return false;
            }

            if (operation is not IInvocationOperation call || !RefersTo(call.Instance, collection))
            {
                continue;
            }

            string type = call.TargetMethod.ContainingType.OriginalDefinition.ToDisplayString();
            if (fill != null && type == "System.Collections.Generic.List<T>" &&
                call.TargetMethod.Name == "Add" && fill.Body.Syntax.Span.Contains(call.Syntax.Span) && IsUnconditional(call, fill))
            {
                adds = true;
                continue;
            }

            if (!IsUnconditional(call, loop) || drains)
            {
                return false;
            }

            drains = (type, call.TargetMethod.Name) switch
            {
                ("System.Collections.Generic.Queue<T>", "Dequeue") or ("System.Collections.Generic.Stack<T>", "Pop") => true,
                ("System.Collections.Generic.List<T>", "RemoveAt") => call.Arguments[0].Value.ConstantValue is { HasValue: true, Value: 0 },
                ("System.Collections.Generic.List<T>", "Remove") => RemovesCompletedTask(loop, collection, call),
                _ => false,
            };
            if (!drains)
            {
                return false;
            }
        }

        return drains && (fill == null || adds);
    }

    // Remove can return false without shrinking the list. Recognize the common
    // case where the item came from awaiting WhenAny on that same list.
    static bool RemovesCompletedTask(ILoopOperation loop, ISymbol collection, IInvocationOperation remove)
    {
        return remove.Arguments[0].Value is ILocalReferenceOperation completed &&
            loop.Body.Descendants().OfType<IVariableDeclaratorOperation>().Any(variable =>
                SymbolEqualityComparer.Default.Equals(variable.Symbol, completed.Local) &&
                variable.Initializer?.Value is IAwaitOperation { Operation: IInvocationOperation whenAny } &&
                whenAny.TargetMethod.Name == "WhenAny" && whenAny.TargetMethod.ContainingType.ToDisplayString() == "System.Threading.Tasks.Task" &&
                whenAny.Arguments.Length == 1 && RefersTo(whenAny.Arguments[0].Value, collection) &&
                IsUnconditional(variable, loop) && !loop.Descendants().Any(op => Writes(op, completed.Local)));
    }

    static bool IsBoundedFanOut(ILoopOperation loop, IBinaryOperation condition)
    {
        // The concurrency cap limits work in flight, not total work. Each refill
        // advances through a finite input, then the outer loop drains the remaining tasks:
        //
        // const int maxParallel = 15;
        // while (next < items.Count || pending.Count > 0)
        // {
        //     while (next < items.Count && pending.Count < maxParallel)
        //     {
        //         pending.Add(ProcessAsync(items[next++]));
        //     }
        //
        //     var completed = await Task.WhenAny(pending);
        //     pending.Remove(completed);
        // }
        return condition.LeftOperand is IBinaryOperation { LeftOperand: ILocalReferenceOperation index } remaining &&
            DrainTarget(condition.RightOperand) is ISymbol pending &&
            loop.Body is IBlockOperation { Operations.Length: > 0 } body &&
            body.Operations[0] is IWhileLoopOperation { Condition: IBinaryOperation fillCondition } fill &&
            fillCondition.OperatorKind == BinaryOperatorKind.ConditionalAnd &&
            fillCondition.LeftOperand is IBinaryOperation check && check.OperatorKind == remaining.OperatorKind &&
            RefersTo(check.LeftOperand, index.Local) &&
            check.RightOperand.Syntax.IsEquivalentTo(remaining.RightOperand.Syntax) &&
            fillCondition.RightOperand is IBinaryOperation
            {
                OperatorKind: BinaryOperatorKind.LessThan,
                LeftOperand: IPropertyReferenceOperation { Property.Name: "Count" } count,
                RightOperand.ConstantValue: { HasValue: true, Value: int maximum },
            }
            && maximum > 0 && RefersTo(count.Instance, pending) &&
            IsBoundedCounter(fill, check) && IsStableLimit(loop, remaining.RightOperand) &&
            CounterWrites(loop, index.Local).Take(2).Count() == 1 && Drains(loop, pending, fill);
    }
}
