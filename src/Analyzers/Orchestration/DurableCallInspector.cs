// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Microsoft.DurableTask.Analyzers.Orchestration;

/// <summary>Walks executable calls in one orchestration, accumulating effects per loop.</summary>
sealed class DurableCallInspector(Compilation compilation, KnownTypeSymbols symbols, Action<Location> report) : OperationWalker
{
    readonly HashSet<ISymbol> active = new(SymbolEqualityComparer.Default);
    readonly Dictionary<IParameterSymbol, IOperation> callbacks = new(SymbolEqualityComparer.Default);
    readonly Dictionary<IMethodSymbol, (bool Work, bool Checkpoint)> effects = new(SymbolEqualityComparer.Default);
    readonly Dictionary<IMethodSymbol, bool> iterators = new(SymbolEqualityComparer.Default);
    int recursionCuts;
    bool schedulesWork;
    bool checkpoints;

    /// <inheritdoc/>
    public override void VisitWhileLoop(IWhileLoopOperation operation) => this.VisitLoop(operation, operation.Condition);

    /// <inheritdoc/>
    public override void VisitForLoop(IForLoopOperation operation)
    {
        // The initializer runs once, but may itself be part of an enclosing loop.
        foreach (IOperation before in operation.Before)
        {
            this.Visit(before);
        }

        this.VisitLoop(operation, operation.Condition);
    }

    /// <inheritdoc/>
    public override void VisitConditional(IConditionalOperation operation)
    {
        if (operation.Condition.ConstantValue is { HasValue: true, Value: bool test })
        {
            this.Visit(test ? operation.WhenTrue : operation.WhenFalse);
            return;
        }

        base.VisitConditional(operation);
    }

    /// <inheritdoc/>
    public override void VisitBinaryOperator(IBinaryOperation operation)
    {
        if (operation.OperatorMethod is null &&
            operation.LeftOperand.ConstantValue is { HasValue: true, Value: bool left } &&
            ((!left && operation.OperatorKind == BinaryOperatorKind.ConditionalAnd) ||
             (left && operation.OperatorKind == BinaryOperatorKind.ConditionalOr)))
        {
            this.Visit(operation.LeftOperand);
            return;
        }

        base.VisitBinaryOperator(operation);
    }

    /// <inheritdoc/>
    public override void VisitAnonymousFunction(IAnonymousFunctionOperation operation)
    {
        // Only visit the body when the delegate is invoked.
    }

    /// <inheritdoc/>
    public override void VisitLocalFunction(ILocalFunctionOperation operation)
    {
        // A declaration does not execute the local function.
    }

    /// <inheritdoc/>
    public override void VisitForEachLoop(IForEachLoopOperation operation)
    {
        base.VisitForEachLoop(operation);
        this.FollowCallback(operation.Collection, enumerate: true);
    }

    /// <inheritdoc/>
    public override void VisitInvocation(IInvocationOperation operation)
    {
        base.VisitInvocation(operation);
        IMethodSymbol method = operation.TargetMethod;
        if (method.MethodKind == MethodKind.DelegateInvoke)
        {
            this.FollowCallback(operation.Instance);
            return;
        }

        if (IsConsumer(method.OriginalDefinition))
        {
            foreach (IArgumentOperation argument in operation.Arguments)
            {
                this.FollowCallback(argument.Value, enumerate: true);
            }
        }

        this.InspectCall(method, operation);
    }

    static bool IsContextMethod(IMethodSymbol targetMethod, KnownTypeSymbols symbols)
    {
        return SymbolEqualityComparer.Default.Equals(targetMethod.ContainingType, symbols.TaskOrchestrationContext) ||
            SymbolEqualityComparer.Default.Equals(targetMethod.ContainingType?.OriginalDefinition, symbols.TaskOrchestrationContext);
    }

    static bool IsConsumer(IMethodSymbol method) => method.ContainingType?.ToDisplayString() switch
    {
        "System.Threading.Tasks.Task" => method.Name is "WhenAll" or "WhenAny" or "Run",
        "System.Collections.Generic.List<T>" => method.Name == "ForEach",
        "System.Linq.Enumerable" => method.Name is "ToArray" or "ToList" or "ToDictionary" or "ToLookup" or
            "All" or "Any" or "Count" or "LongCount" or "First" or "FirstOrDefault" or "Last" or "LastOrDefault" or
            "Single" or "SingleOrDefault" or "Aggregate" or "Sum" or "Min" or "Max",
        _ => false,
    };

    static IOperation? LocalValue(ILocalReferenceOperation reference)
    {
        // Prefer the nearest preceding direct assignment, never an assignment in
        // an unrelated function or a statement after the use.
        for (IOperation? parent = reference.Parent; parent != null; parent = parent.Parent)
        {
            if (parent is not IBlockOperation block)
            {
                continue;
            }

            foreach (IOperation statement in block.Operations.Reverse())
            {
                if (statement.Syntax.Span.End <= reference.Syntax.SpanStart &&
                    statement is IExpressionStatementOperation { Operation: ISimpleAssignmentOperation assignment } &&
                    assignment.Target is ILocalReferenceOperation target &&
                    SymbolEqualityComparer.Default.Equals(target.Local, reference.Local))
                {
                    return assignment.Value;
                }
            }
        }

        SyntaxNode? declaration = reference.Local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();
        if (declaration is VariableDeclaratorSyntax variable &&
            reference.SemanticModel?.GetOperation(variable) is IVariableDeclaratorOperation declarator)
        {
            return declarator.Initializer?.Value;
        }

        return null;
    }

    void VisitLoop(ILoopOperation loop, IOperation? condition)
    {
        if (condition?.ConstantValue is { HasValue: true, Value: false } && loop is not IWhileLoopOperation { ConditionIsTop: false })
        {
            return;
        }

        bool outerWork = this.schedulesWork;
        bool outerCheckpoint = this.checkpoints;
        this.schedulesWork = this.checkpoints = false;
        this.Visit(condition);
        bool durablePredicate = this.schedulesWork;
        this.Visit(loop.Body);
        if (loop is IForLoopOperation forLoop)
        {
            foreach (IOperation increment in forLoop.AtLoopBottom)
            {
                this.Visit(increment);
            }
        }

        // The inner loop's work counts toward the outer loop, but a ContinueAsNew
        // outside the inner loop must not suppress a warning inside it.
        bool loopSchedulesWork = this.schedulesWork;
        bool loopCheckpoints = this.checkpoints;
        this.schedulesWork = outerWork || loopSchedulesWork;
        this.checkpoints = outerCheckpoint || loopCheckpoints;

        if (loopSchedulesWork && !loopCheckpoints &&
            LoopClassifier.Classify(loop, condition, durablePredicate, symbols) == LoopClassifier.Result.PotentiallyUnbounded)
        {
            report(loop.Syntax.GetFirstToken().GetLocation());
        }
    }

    bool IsIterator(IMethodSymbol method)
    {
        if (method.ReturnType.Name is not ("IEnumerable" or "IEnumerator" or "IAsyncEnumerable" or "IAsyncEnumerator"))
        {
            return false;
        }

        // A yield inside a nested function doesn't make its enclosing method an iterator.
        if (!this.iterators.TryGetValue(method, out bool iterator))
        {
            iterator = method.DeclaringSyntaxReferences.Select(reference => reference.GetSyntax())
                .Any(root => root.DescendantNodes(node => node == root ||
                    node is not (LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax))
                    .OfType<YieldStatementSyntax>().Any());
            this.iterators[method] = iterator;
        }

        return iterator;
    }

    bool TryEnter(ISymbol symbol)
    {
        if (this.active.Add(symbol))
        {
            return true;
        }

        // Every enclosing helper now has a partial view of the cycle. Keep
        // its effects for this call, but don't reuse them at another call site.
        this.recursionCuts++;
        return false;
    }

    void InspectCall(IMethodSymbol method, IOperation site, bool enumerate = false)
    {
        if (IsContextMethod(method, symbols))
        {
            this.checkpoints |= method.Name == "ContinueAsNew";
            this.schedulesWork |= method.Name is not (
                "ContinueAsNew" or "CreateReplaySafeLogger" or "GetInput" or "NewGuid" or "SetCustomStatus" or "CompareVersionTo");
            return;
        }

        // An override may omit ContinueAsNew. Keep possible work, but don't let
        // the base body alone suppress a warning, even on a cache hit.
        bool canOverride = !method.IsSealed && site is
            IInvocationOperation { IsVirtual: true, Instance: not { Type.IsSealed: true } } or
            IMethodReferenceOperation { IsVirtual: true, Instance: not { Type.IsSealed: true } };
        bool priorCheckpoint = this.checkpoints;
        if (enumerate && !this.IsIterator(method.OriginalDefinition))
        {
            this.FollowReturnedQuery(method.OriginalDefinition);
        }
        else
        {
            this.InspectMethod(method, site as IInvocationOperation, enumerate);
        }

        if (canOverride)
        {
            this.checkpoints = priorCheckpoint;
        }
    }

    void InspectMethod(IMethodSymbol method, IInvocationOperation? call, bool enumerate)
    {
        method = method.OriginalDefinition;
        if (method.DeclaringSyntaxReferences.IsEmpty || (!enumerate && this.IsIterator(method)))
        {
            return;
        }

        // Repeated calls through a diamond-shaped helper graph should not rewalk
        // every path. A captured or supplied callback can change the result.
        bool cacheable = method.MethodKind == MethodKind.Ordinary && this.callbacks.Count == 0 &&
            !method.Parameters.Any(p => p.Type.TypeKind == TypeKind.Delegate);
        if (cacheable && this.effects.TryGetValue(method, out var effect))
        {
            this.schedulesWork |= effect.Work;
            this.checkpoints |= effect.Checkpoint;
            return;
        }

        if (!this.TryEnter(method))
        {
            return;
        }

        int cutsAtEntry = this.recursionCuts;
        bool outerWork = this.schedulesWork;
        bool outerCheckpoint = this.checkpoints;
        this.schedulesWork = this.checkpoints = false;

        // Bind direct callbacks for the duration of this call, including local
        // functions capturing its parameters. Do not infer arbitrary forwarding.
        foreach (IArgumentOperation argument in call?.Arguments ?? [])
        {
            if (argument.Parameter is { Type.TypeKind: TypeKind.Delegate } parameter &&
                argument.Value is not IParameterReferenceOperation)
            {
                this.callbacks[parameter.OriginalDefinition] = argument.Value;
            }
        }

        foreach (SyntaxReference declaration in method.DeclaringSyntaxReferences.Where(d => compilation.ContainsSyntaxTree(d.SyntaxTree)))
        {
            SemanticModel model = compilation.GetSemanticModel(declaration.SyntaxTree);
            IOperation? body = model.GetOperation(declaration.GetSyntax());
            this.Visit(body is ILocalFunctionOperation local ? local.Body : body);
        }

        foreach (IParameterSymbol parameter in method.Parameters)
        {
            this.callbacks.Remove(parameter);
        }

        this.active.Remove(method);
        if (cacheable && this.recursionCuts == cutsAtEntry)
        {
            this.effects[method] = (this.schedulesWork, this.checkpoints);
        }

        this.schedulesWork |= outerWork;
        this.checkpoints |= outerCheckpoint;
    }

    void FollowCallback(IOperation? target, bool enumerate = false)
    {
        switch (target)
        {
            case IConditionalAccessInstanceOperation instance:
                for (IOperation? parent = instance.Parent; parent != null; parent = parent.Parent)
                {
                    if (parent is IConditionalAccessOperation access)
                    {
                        this.FollowCallback(access.Operation);
                        break;
                    }
                }

                break;
            case IConversionOperation conversion:
                this.FollowCallback(conversion.Operand, enumerate);
                break;
            case IDelegateCreationOperation creation:
                this.FollowCallback(creation.Target);
                break;
            case ILocalReferenceOperation reference when this.TryEnter(reference.Local):
                this.FollowCallback(LocalValue(reference), enumerate);
                this.active.Remove(reference.Local);
                break;
            case IParameterReferenceOperation parameter when this.callbacks.TryGetValue(parameter.Parameter, out IOperation value):
                this.FollowCallback(value);
                break;
            case IAnonymousFunctionOperation lambda when this.TryEnter(lambda.Symbol):
                this.Visit(lambda.Body);
                this.active.Remove(lambda.Symbol);
                break;
            case IMethodReferenceOperation method:
                this.InspectCall(method.Method, method);
                break;
            case IInvocationOperation query when enumerate && query.TargetMethod.ContainingType?.ToDisplayString() == "System.Linq.Enumerable" &&
                query.TargetMethod.Name is "Select" or "SelectMany" or "Where":
                foreach (IArgumentOperation argument in query.Arguments)
                {
                    this.FollowCallback(argument.Value, enumerate: true);
                }

                break;
            case IInvocationOperation helper when enumerate:
                this.InspectCall(helper.TargetMethod, helper, enumerate: true);
                break;
        }
    }

    void FollowReturnedQuery(IMethodSymbol method)
    {
        if (method.DeclaringSyntaxReferences.Length != 1)
        {
            return;
        }

        SyntaxReference declaration = method.DeclaringSyntaxReferences[0];
        if (!compilation.ContainsSyntaxTree(declaration.SyntaxTree) || !this.TryEnter(method))
        {
            return;
        }

        // Only a consumer triggers a deferred selector, not the return itself.
        SemanticModel model = compilation.GetSemanticModel(declaration.SyntaxTree);
        IBlockOperation? body = model.GetOperation(declaration.GetSyntax()) switch
        {
            IMethodBodyOperation source => source.ExpressionBody ?? source.BlockBody,
            ILocalFunctionOperation local => local.Body,
            _ => null,
        };
        if (body is { Operations.Length: 1 } && body.Operations[0] is IReturnOperation result)
        {
            this.FollowCallback(result.ReturnedValue, enumerate: true);
        }

        this.active.Remove(method);
    }
}
