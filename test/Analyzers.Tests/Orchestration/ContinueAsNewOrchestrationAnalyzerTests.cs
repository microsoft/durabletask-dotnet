// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.CodeAnalysis.Testing;
using Microsoft.DurableTask.Analyzers.Orchestration;

using VerifyCS = Microsoft.DurableTask.Analyzers.Tests.Verifiers.CSharpAnalyzerVerifier<Microsoft.DurableTask.Analyzers.Orchestration.ContinueAsNewOrchestrationAnalyzer>;

namespace Microsoft.DurableTask.Analyzers.Tests.Orchestration;

public class ContinueAsNewOrchestrationAnalyzerTests
{
    [Fact]
    public async Task EmptyCodeHasNoDiag()
    {
        string code = @"";

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code);
    }

    [Fact]
    public async Task TaskOrchestratorWhileTrueWithExternalEventNoContinueAsNew_ReportsDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<object, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, object input)
    {
        {|#0:while|} (true)
        {
            var item = await context.WaitForExternalEvent<string>(""new-work"");
            await context.CallActivityAsync<string>(""ProcessItem"", item);
        }
    }
}
");
        DiagnosticResult expected = BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator");

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, expected);
    }

    [Fact]
    public async Task TaskOrchestratorWhileTrueWithSubOrchestratorNoContinueAsNew_ReportsDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<object, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, object input)
    {
        {|#0:while|} (true)
        {
            await context.CallSubOrchestratorAsync<string>(""ProcessItem"", null);
        }
    }
}
");
        DiagnosticResult expected = BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator");

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, expected);
    }

    [Fact]
    public async Task TaskOrchestratorWhileTrueWithContextCallsNoContinueAsNew_ReportsDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<object, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, object input)
    {
        {|#0:while|} (true)
        {
            await context.CallActivityAsync<string>(""DoWork"", ""input"");
            await context.CreateTimer(TimeSpan.FromSeconds(30), CancellationToken.None);
        }
    }
}
");
        DiagnosticResult expected = BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator");

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, expected);
    }

    [Fact]
    public async Task TaskOrchestratorWhileTrueWithContinueAsNew_NoDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<object, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, object input)
    {
        int count = 0;
        while (true)
        {
            var item = await context.WaitForExternalEvent<string>(""new-work"");
            await context.CallSubOrchestratorAsync<string>(""ProcessItem"", item);
            count++;
            if (count >= 100)
            {
                context.ContinueAsNew(count);
                return null;
            }
        }
    }
}
");

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code);
    }

    [Fact]
    public async Task TaskOrchestratorWhileTrueWithOnlyActivitiesAndContinueAsNew_NoDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<object, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, object input)
    {
        while (true)
        {
            await context.CallActivityAsync<string>(""DoWork"", ""input"");
            await context.CreateTimer(TimeSpan.FromSeconds(30), CancellationToken.None);
            context.ContinueAsNew(null);
            return null;
        }
    }
}
");

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code);
    }

    [Fact]
    public async Task TaskOrchestratorNoWhileTrue_NoDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<string, string>
{
    public override async Task<string> RunAsync(TaskOrchestrationContext context, string input)
    {
        var result = await context.CallActivityAsync<string>(""DoWork"", input);
        return result;
    }
}
");

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code);
    }

    [Fact]
    public async Task TaskOrchestratorWhileTrueNoContextCalls_NoDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<string, string>
{
    public override async Task<string> RunAsync(TaskOrchestrationContext context, string input)
    {
        int i = 0;
        while (true)
        {
            i++;
            if (i > 10) return ""done"";
        }
    }
}
");

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code);
    }

    [Fact]
    public async Task DurableFunctionWhileTrueWithExternalEventNoContinueAsNew_ReportsDiagnostic()
    {
        string code = Wrapper.WrapDurableFunctionOrchestration(@"
[Function(""Run"")]
async Task<object> Method([OrchestrationTrigger] TaskOrchestrationContext context)
{
    {|#0:while|} (true)
    {
        var item = await context.WaitForExternalEvent<string>(""new-work"");
        await context.CallActivityAsync<string>(""ProcessItem"", item);
    }
}
");
        DiagnosticResult expected = BuildDiagnostic().WithLocation(0).WithArguments("Run");

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, expected);
    }

    [Fact]
    public async Task FuncOrchestratorWhileTrueWithContextCallsNoContinueAsNew_ReportsDiagnostic()
    {
        string code = Wrapper.WrapFuncOrchestrator(@"
tasks.AddOrchestratorFunc<string>(""Run"", async context =>
{
    {|#0:while|} (true)
    {
        var item = await context.WaitForExternalEvent<string>(""new-work"");
        await context.CallActivityAsync<string>(""ProcessItem"", item);
    }
});
");
        DiagnosticResult expected = BuildDiagnostic().WithLocation(0).WithArguments("Run");

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, expected);
    }

    [Fact]
    public async Task FuncOrchestratorWhileTrueNoContextCalls_NoDiagnostic()
    {
        string code = Wrapper.WrapFuncOrchestrator(@"
tasks.AddOrchestratorFunc<string>(""Run"", async context =>
{
    int i = 0;
    while (true)
    {
        i++;
        if (i > 10) return ""done"";
    }
});
");

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code);
    }

    [Fact]
    public async Task TaskOrchestratorPollingWhileConditionNoContinueAsNew_ReportsDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<object, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, object input)
    {
        bool isComplete = false;
        {|#0:while|} (!isComplete)
        {
            isComplete = await context.CallActivityAsync<bool>(""CheckStatus"", input);
            if (!isComplete)
            {
                await context.CreateTimer(TimeSpan.FromSeconds(10), CancellationToken.None);
            }
        }

        return ""done"";
    }
}
");
        DiagnosticResult expected = BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator");

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, expected);
    }

    [Fact]
    public async Task TaskOrchestratorStateMachineWhileNotNullNoContinueAsNew_ReportsDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<string, string>
{
    public override async Task<string> RunAsync(TaskOrchestrationContext context, string state)
    {
        {|#0:while|} (state != null)
        {
            state = await context.CallActivityAsync<string>(""AdvanceState"", state);
        }

        return ""completed"";
    }
}
");
        DiagnosticResult expected = BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator");

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, expected);
    }

    [Fact]
    public async Task TaskOrchestratorPollingWhileConditionWithContinueAsNew_NoDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<int, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, int pollCount)
    {
        string status = ""Pending"";
        while (status == ""Pending"")
        {
            status = await context.CallActivityAsync<string>(""CheckStatus"", null);
            pollCount++;
            if (pollCount >= 20)
            {
                context.ContinueAsNew(pollCount);
                return null;
            }

            await context.CreateTimer(TimeSpan.FromSeconds(5), CancellationToken.None);
        }

        return status;
    }
}
");

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code);
    }

    [Fact]
    public async Task TaskOrchestratorDoWhileNoContinueAsNew_ReportsDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<object, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, object input)
    {
        bool done;
        {|#0:do|}
        {
            done = await context.CallActivityAsync<bool>(""PollWork"", input);
            if (!done)
            {
                await context.CreateTimer(TimeSpan.FromSeconds(15), CancellationToken.None);
            }
        }
        while (!done);

        return ""complete"";
    }
}
");
        DiagnosticResult expected = BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator");

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, expected);
    }

    [Fact]
    public async Task TaskOrchestratorDoWhileWithContinueAsNew_NoDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<object, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, object input)
    {
        bool done;
        do
        {
            done = await context.CallActivityAsync<bool>(""PollWork"", input);
            if (!done)
            {
                await context.CreateTimer(TimeSpan.FromSeconds(15), CancellationToken.None);
                context.ContinueAsNew(input);
                return null;
            }
        }
        while (!done);

        return ""complete"";
    }
}
");

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code);
    }

    [Fact]
    public async Task TaskOrchestratorUnboundedForLoopNoContinueAsNew_ReportsDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<object, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, object input)
    {
        {|#0:for|} (;;)
        {
            var evt = await context.WaitForExternalEvent<string>(""work"");
            await context.CallActivityAsync<string>(""Process"", evt);
        }
    }
}
");
        DiagnosticResult expected = BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator");

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, expected);
    }

    [Fact]
    public async Task TaskOrchestratorUnboundedForLoopWithContinueAsNew_NoDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<object, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, object input)
    {
        int iteration = 0;
        for (;;)
        {
            var evt = await context.WaitForExternalEvent<string>(""work"");
            await context.CallActivityAsync<string>(""Process"", evt);
            if (++iteration >= 50)
            {
                context.ContinueAsNew(input);
                return null;
            }
        }
    }
}
");

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code);
    }

    [Fact]
    public async Task TaskOrchestratorBoundedForAndWhileCounterLoops_NoDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<object, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, object input)
    {
        for (int i = 0; i < 5; i++)
        {
            await context.CallActivityAsync<string>(""Step"", i);
        }

        int retry = 0;
        while (retry < 3)
        {
            await context.CallActivityAsync<string>(""RetryStep"", retry);
            retry++;
        }

        return ""done"";
    }
}
");

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code);
    }

    [Fact]
    public async Task TaskOrchestratorLoopCallingHelperWithActivityNoContinueAsNew_ReportsDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<object, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, object input)
    {
        bool done = false;
        {|#0:while|} (!done)
        {
            done = await ExecutePollIterationAsync(context, input);
        }

        return ""done"";
    }

    private static async Task<bool> ExecutePollIterationAsync(TaskOrchestrationContext context, object input)
    {
        bool complete = await context.CallActivityAsync<bool>(""CheckWork"", input);
        if (!complete)
        {
            await context.CreateTimer(TimeSpan.FromSeconds(30), CancellationToken.None);
        }

        return complete;
    }
}
");
        DiagnosticResult expected = BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator");

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, expected);
    }

    [Fact]
    public async Task TaskOrchestratorLoopCallingHelperWithContinueAsNew_NoDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<int, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, int count)
    {
        while (true)
        {
            await context.CallActivityAsync<string>(""ProcessBatch"", count);
            count++;
            if (TryCheckpoint(context, count))
            {
                return null;
            }
        }
    }

    private static bool TryCheckpoint(TaskOrchestrationContext context, int count)
    {
        if (count >= 25)
        {
            context.ContinueAsNew(count);
            return true;
        }

        return false;
    }
}
");

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code);
    }

    [Fact]
    public async Task TaskOrchestratorBoundedRetryWithConditionalAnd_NoDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<object, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, object input)
    {
        int retry = 0;
        bool done = false;
        while (retry < 3 && !done)
        {
            done = await context.CallActivityAsync<bool>(""Poll"", input);
            retry++;
        }

        int attempt = 0;
        while (!done && attempt < 5)
        {
            done = await context.CallActivityAsync<bool>(""PollAgain"", input);
            attempt += 1;
        }

        return ""done"";
    }
}
");

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code);
    }

    [Fact]
    public async Task TaskOrchestratorBoundedRetryWithConditionalOr_ReportsDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<object, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, object input)
    {
        int retry = 0;
        bool done = false;
        {|#0:while|} (retry < 3 || !done)
        {
            done = await context.CallActivityAsync<bool>(""Poll"", input);
            retry++;
        }

        return ""done"";
    }
}
");
        DiagnosticResult expected = BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator");

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, expected);
    }

    [Fact]
    public async Task TaskOrchestratorNonProgressingCounterUpdates_ReportsDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<object, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, object input)
    {
        int retry = 0;
        {|#0:while|} (retry < 3)
        {
            await context.CallActivityAsync<string>(""Step"", retry);
            retry += 0;
        }

        {|#1:for|} (int i = 0; i != 3; i += 2)
        {
            await context.CallActivityAsync<string>(""Step"", i);
        }

        int state = 0;
        {|#2:while|} (state < 3)
        {
            state = await context.CallActivityAsync<int>(""Next"", state) + 1;
        }

        int resetCounter = 0;
        {|#3:while|} (resetCounter < 3)
        {
            await context.CallActivityAsync<string>(""Step"", resetCounter);
            resetCounter++;
            resetCounter = 0;
        }

        return ""done"";
    }
}
");
        DiagnosticResult[] expected =
        [
            BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator"),
            BuildDiagnostic().WithLocation(1).WithArguments("MyOrchestrator"),
            BuildDiagnostic().WithLocation(2).WithArguments("MyOrchestrator"),
            BuildDiagnostic().WithLocation(3).WithArguments("MyOrchestrator"),
        ];

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, expected);
    }

    [Fact]
    public async Task TaskOrchestratorMutableLoopBoundReassignedBeforeLoop_ReportsDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<object, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, object input)
    {
        int limit = 3;
        limit = int.MaxValue;
        {|#0:for|} (int i = 0; i < limit; i++)
        {
            await context.CallActivityAsync<string>(""Step"", i);
        }

        int unmodifiedLimit = 3;
        for (int j = 0; j < unmodifiedLimit; j++)
        {
            await context.CallActivityAsync<string>(""Step"", j);
        }

        return ""done"";
    }
}
");
        DiagnosticResult expected = BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator");

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, expected);
    }

    [Fact]
    public async Task TaskOrchestratorLoopHeaderCallsWithoutBodyCalls_ReportsDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<object, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, object input)
    {
        {|#0:while|} (!await context.CallActivityAsync<bool>(""CheckStatus"", input))
        {
        }

        {|#1:do|}
        {
        }
        while (!await context.CallActivityAsync<bool>(""CheckDoWhileStatus"", input));

        bool done = false;
        {|#2:for|} (; !done; done = await context.CallActivityAsync<bool>(""CheckForStepStatus"", input))
        {
        }

        return ""done"";
    }
}
");
        DiagnosticResult[] expected =
        [
            BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator"),
            BuildDiagnostic().WithLocation(1).WithArguments("MyOrchestrator"),
            BuildDiagnostic().WithLocation(2).WithArguments("MyOrchestrator"),
        ];

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, expected);
    }

    [Fact]
    public async Task TaskOrchestratorExecutedDelegatesAndConsumedCallbacks_ReportsDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
using System.Linq;

public class MyOrchestrator : TaskOrchestrator<object, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, object input)
    {
        bool runFirst = false;
        {|#0:while|} (runFirst)
        {
            Func<Task> step = () => context.CallActivityAsync(""Step"", input);
            await step();
        }

        string[] items = new[] { ""a"", ""b"" };
        bool runSecond = false;
        {|#1:while|} (runSecond)
        {
            await Task.WhenAll(items.Select(item => context.CallActivityAsync(""ProcessItem"", item)));
        }

        bool runThird = false;
        while (runThird)
        {
            Func<Task> unused = () => context.CallActivityAsync(""UnusedStep"", input);
            Task UnusedLocalFunction() => context.CallActivityAsync(""UnusedLocal"", input);
            break;
        }

        return ""done"";
    }
}
");
        DiagnosticResult[] expected =
        [
            BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator"),
            BuildDiagnostic().WithLocation(1).WithArguments("MyOrchestrator"),
        ];

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, expected);
    }

    [Fact]
    public async Task TaskOrchestratorCounterOverflowAndMultipleStepLoopBounds_ReportsDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<object, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, object input)
    {
        {|#0:for|} (byte i = 0; i < 200; i += 128)
        {
            await context.CallActivityAsync(""Step"", i);
        }

        {|#1:for|} (int j = 0; j != 3; j++)
        {
            await context.CallActivityAsync(""Step"", j);
            j++;
        }

        return ""done"";
    }
}
");
        DiagnosticResult[] expected =
        [
            BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator"),
            BuildDiagnostic().WithLocation(1).WithArguments("MyOrchestrator"),
        ];

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, expected);
    }

    [Fact]
    public async Task TaskOrchestratorBoundedRetryWithEarlyBreakOrReturn_OnlyContinueReportsDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<object, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, object input)
    {
        int retry = 0;
        while (retry < 3)
        {
            if (await context.CallActivityAsync<bool>(""Try"", input))
            {
                break;
            }

            retry++;
        }

        int attempt = 0;
        {|#0:while|} (attempt < 3)
        {
            if (await context.CallActivityAsync<bool>(""TryContinue"", input))
            {
                continue;
            }

            attempt++;
        }

        return ""done"";
    }
}
");
        DiagnosticResult expected = BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator");

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, expected);
    }

    [Fact]
    public async Task TaskOrchestratorDelegateSemantics_HandlesUninvokedArgsMethodGroupsAndReachingDefs()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<object, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, object input)
    {
        Action unusedCheckpoint = () => context.ContinueAsNew(input);
        bool runUninvokedHelper = false;
        {|#0:while|} (runUninvokedHelper)
        {
            await context.CallActivityAsync(""Step"", input);
            Register(unusedCheckpoint);
        }

        Action<object, bool> methodGroupCheckpoint = context.ContinueAsNew;
        bool runMethodGroup = false;
        while (runMethodGroup)
        {
            await context.CallActivityAsync(""Step"", input);
            methodGroupCheckpoint(input, true);
        }

        Action postLoopAssigned = () => { };
        bool runPostLoopAssigned = false;
        {|#1:while|} (runPostLoopAssigned)
        {
            await context.CallActivityAsync(""Step"", input);
            postLoopAssigned();
        }

        postLoopAssigned = () => context.ContinueAsNew(input);

        Action overwrittenCheckpoint = () => context.ContinueAsNew(input);
        overwrittenCheckpoint = () => { };
        bool runOverwritten = false;
        {|#2:while|} (runOverwritten)
        {
            await context.CallActivityAsync(""Step"", input);
            overwrittenCheckpoint();
        }

        return ""done"";
    }

    private static void Register(Action callback)
    {
    }
}
");
        DiagnosticResult[] expected =
        [
            BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator"),
            BuildDiagnostic().WithLocation(1).WithArguments("MyOrchestrator"),
            BuildDiagnostic().WithLocation(2).WithArguments("MyOrchestrator"),
        ];

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, expected);
    }

    [Fact]
    public async Task TaskOrchestratorBoundedCollectionCountReadonlyAndPostLoopReset_NoDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
using System.Collections.Generic;
using System.Linq;

public class MyOrchestrator : TaskOrchestrator<List<string>, object>
{
    private readonly int maxDeliveryAttempts = 10;

    public override async Task<object> RunAsync(TaskOrchestrationContext context, List<string> workItems)
    {
        var items = new[] { ""A"", ""B"" };
        for (int i = 0; i < items.Length; i++)
        {
            await context.CallActivityAsync(""Process"", items[i]);
        }

        int remaining = 3;
        while (remaining-- > 0)
        {
            await context.CallActivityAsync(""DecrementStep"", remaining);
        }

        int attempt = 0;
        while (attempt < 3)
        {
            attempt++;
            await context.CallActivityAsync(""TryStep"", attempt);
        }

        attempt = 0;

        int deliveryAttempt = 0;
        while (deliveryAttempt < this.maxDeliveryAttempts)
        {
            deliveryAttempt++;
            if (await context.CallActivityAsync<bool>(""SendWebhook"", deliveryAttempt))
            {
                break;
            }
        }

        var pending = workItems.Select(w => context.CallActivityAsync<string>(""Resolve"", w)).ToList();
        while (pending.Count > 0)
        {
            var completed = await Task.WhenAny(pending);
            pending.Remove(completed);
            await context.CallActivityAsync(""FollowUp"", await completed);
        }

        const int maxParallel = 15;
        int nextIndex = 0;
        var inFlight = new List<Task<bool>>();
        while (nextIndex < workItems.Count || inFlight.Count > 0)
        {
            while (nextIndex < workItems.Count && inFlight.Count < maxParallel)
            {
                var item = workItems[nextIndex++];
                inFlight.Add(context.CallActivityAsync<bool>(""PullData"", item));
            }

            if (inFlight.Count == 0)
            {
                break;
            }

            var doneTask = await Task.WhenAny(inFlight);
            inFlight.Remove(doneTask);
        }

        return ""done"";
    }
}
");

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code);
    }

    [Fact]
    public async Task TaskOrchestratorNarrowingCastConditionalInvokeLinqForwardingAndUnusedFunctions_ReportsDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
using System.Linq;

public class MyOrchestrator : TaskOrchestrator<object, object>
{
    private static readonly int[] Items = [1, 2];

    public override async Task<object> RunAsync(TaskOrchestrationContext context, object input)
    {
        {|#0:for|} (int i = 0; i < 200; i = unchecked((byte)(i + 128)))
        {
            await context.CallActivityAsync(""NarrowingStep"", i);
        }

        Func<Task>? step = () => context.CallActivityAsync(""ConditionalStep"", input);
        bool pollConditional = false;
        {|#1:while|} (pollConditional)
        {
            await (step?.Invoke() ?? Task.CompletedTask);
        }

        bool pollLinqHelper = false;
        {|#2:while|} (pollLinqHelper)
        {
            await RunBatch(x => context.CallActivityAsync(""LinqStep"", x));
        }

        Action checkpoint = () => { };
        void UnusedAssign()
        {
            checkpoint = () => context.ContinueAsNew(input);
        }

        bool pollUnusedAssign = false;
        {|#3:while|} (pollUnusedAssign)
        {
            await context.CallActivityAsync(""Step"", input);
            checkpoint();
        }

        bool pollUnusedCallback = false;
        {|#4:while|} (pollUnusedCallback)
        {
            await context.CallActivityAsync(""Step"", input);
            RegisterUnused(() => context.ContinueAsNew(input));
        }

        bool pollDeadIfFalse = false;
        {|#5:while|} (pollDeadIfFalse)
        {
            await context.CallActivityAsync(""Step"", input);
            if (false)
            {
                context.ContinueAsNew(input);
            }
        }

        return ""done"";
    }

    private static Task RunBatch(Func<int, Task> step) => Task.WhenAll(Items.Select(step));

    private static void RegisterUnused(Action callback)
    {
        Action unused = () => callback();
    }
}
");
        DiagnosticResult[] expected =
        [
            BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator"),
            BuildDiagnostic().WithLocation(1).WithArguments("MyOrchestrator"),
            BuildDiagnostic().WithLocation(2).WithArguments("MyOrchestrator"),
            BuildDiagnostic().WithLocation(3).WithArguments("MyOrchestrator"),
            BuildDiagnostic().WithLocation(4).WithArguments("MyOrchestrator"),
            BuildDiagnostic().WithLocation(5).WithArguments("MyOrchestrator"),
        ];

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, expected);
    }

    [Fact]
    public async Task TaskOrchestratorSpeculativeDelegateScanAndReassignedDelegate_NoDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
using System.Collections.Generic;

public class MyOrchestrator : TaskOrchestrator<object, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, object input)
    {
        var callbacks = new List<Action>();
        Action savedCheckpoint = () => context.ContinueAsNew(input);
        bool runFirst = false;
        while (runFirst)
        {
            await context.CallActivityAsync(""Poll"", input);
            callbacks.Add(savedCheckpoint);
            savedCheckpoint();
        }

        Action reassignedCheckpoint = () => { };
        bool runSecond = false;
        while (runSecond)
        {
            await context.CallActivityAsync(""Poll"", input);
            reassignedCheckpoint = () => { };
            reassignedCheckpoint();
            reassignedCheckpoint = () => context.ContinueAsNew(input);
            reassignedCheckpoint();
        }

        return ""done"";
    }
}
");

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code);
    }

    [Fact]
    public async Task TaskOrchestratorRound4BoundedPatternsFiniteForEachAndStoredCallbacks_NoDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
using System.Collections.Generic;
using System.Linq;

public class MyOrchestrator : TaskOrchestrator<object, object>
{
    private static readonly Action<int> RecurseNoOp = n =>
    {
        if (n > 0)
        {
            RecurseNoOp(n - 1);
        }
    };

    private static readonly Action AliasA = () => AliasB();
    private static readonly Action AliasB = () => AliasA();

    public override async Task<object> RunAsync(TaskOrchestrationContext context, object input)
    {
        int i = 0;
        for (; i < 5; i++)
        {
            await context.CallActivityAsync(""PreDeclaredForStep"", i);
        }

        foreach (int item in new[] { 1, 2 })
        {
            await context.CallActivityAsync(""BatchStep"", item);
            await context.CreateTimer(TimeSpan.FromSeconds(1), CancellationToken.None);
        }

        DateTime deadline = context.CurrentUtcDateTime.AddMinutes(5);
        while (context.CurrentUtcDateTime < deadline)
        {
            await context.CallActivityAsync(""DeadlinePoll"", input);
            await context.CreateTimer(context.CurrentUtcDateTime.AddSeconds(10), CancellationToken.None);
        }

        int exitCount = 0;
        while (true)
        {
            await context.CallActivityAsync(""BoundedBreakStep"", exitCount);
            exitCount++;
            if (exitCount >= 3)
            {
                break;
            }
        }

        var storedCallbacks = new List<Func<Task>>();
        int[] items = new[] { 1, 2 };
        bool buildOnly = false;
        while (buildOnly)
        {
            RecurseNoOp(3);
            AliasA();
            storedCallbacks.Add(() => context.CallActivityAsync(""DeferredStep"", input));
            IEnumerable<Task> unenumerated = items.Select(x => context.CallActivityAsync(""UnmaterializedStep"", x));
        }

        return ""done"";
    }
}
");

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code);
    }

    [Fact]
    public async Task TaskOrchestratorRound4UnsoundBoundShortcuts_ReportsDiagnostic()
    {
        string code = Wrapper.WrapTaskOrchestrator(@"
using System.Collections.Generic;

public class RetryOptions
{
    public int MaxRetries { get; set; }
}

public class LoopState
{
    public int Limit { get; set; }
}

public class MyOrchestrator : TaskOrchestrator<int, object>
{
    private readonly int zeroStep = 0;

    public override async Task<object> RunAsync(TaskOrchestrationContext context, int stepParam)
    {
        RetryOptions options = new RetryOptions { MaxRetries = 3 };
        {|#0:while|} (options is { MaxRetries: > 0 })
        {
            await context.CallActivityAsync(""PatternPoll"", stepParam);
        }

        int prefixCounter = 0;
        {|#1:while|} (++prefixCounter != 0)
        {
            await context.CallActivityAsync(""PrefixNotEqualsStep"", prefixCounter);
        }

        LoopState state = new LoopState { Limit = 3 };
        int mutIdx = 0;
        {|#2:while|} (mutIdx < state.Limit)
        {
            await context.CallActivityAsync(""MutablePropertyBound"", mutIdx);
            mutIdx++;
            state.Limit++;
        }

        var pending = new List<int> { 1, 2 };
        {|#3:while|} (pending.Count > 0)
        {
            if (await context.CallActivityAsync<bool>(""IsComplete"", pending[0]))
            {
                pending.RemoveAt(0);
            }

            void UnusedRemove() => pending.RemoveAt(0);
        }

        {|#4:while|} (context.CurrentUtcDateTime < context.CurrentUtcDateTime.AddMinutes(1))
        {
            await context.CallActivityAsync(""MovingDeadlinePoll"", stepParam);
            await context.CreateTimer(context.CurrentUtcDateTime.AddSeconds(5), CancellationToken.None);
        }

        int guardedCount = 0;
        bool stopFlag = false;
        {|#5:while|} (true)
        {
            await context.CallActivityAsync(""ConditionalBreakPoll"", guardedCount);
            guardedCount++;
            if (guardedCount >= 3 && stopFlag)
            {
                break;
            }
        }

        int resetCount = 0;
        {|#6:while|} (true)
        {
            await context.CallActivityAsync(""ResetBreakPoll"", resetCount);
            resetCount++;
            resetCount = 0;
            if (resetCount >= 3)
            {
                break;
            }
        }

        int innerWhileRetry = 0;
        {|#7:while|} (innerWhileRetry < 3)
        {
            await context.CallActivityAsync(""InnerWhileFalsePoll"", innerWhileRetry);
            while (false)
            {
                innerWhileRetry++;
            }
        }

        int paramStepRetry = 0;
        {|#8:while|} (paramStepRetry < 3)
        {
            await context.CallActivityAsync(""ParamStepPoll"", paramStepRetry);
            paramStepRetry += stepParam;
        }

        int zeroFieldRetry = 0;
        {|#9:while|} (zeroFieldRetry < 3)
        {
            await context.CallActivityAsync(""ZeroFieldStepPoll"", zeroFieldRetry);
            zeroFieldRetry += this.zeroStep;
        }

        bool deadHelperFlag = false;
        {|#10:while|} (deadHelperFlag)
        {
            await context.CallActivityAsync(""DeadHelperPoll"", stepParam);
            RegisterDeadBranch(() => context.ContinueAsNew(stepParam));
        }

        return ""done"";
    }

    private static void RegisterDeadBranch(Action callback)
    {
        if (false)
        {
            callback();
        }
    }
}
");
        DiagnosticResult[] expected =
        [
            BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator"),
            BuildDiagnostic().WithLocation(1).WithArguments("MyOrchestrator"),
            BuildDiagnostic().WithLocation(2).WithArguments("MyOrchestrator"),
            BuildDiagnostic().WithLocation(3).WithArguments("MyOrchestrator"),
            BuildDiagnostic().WithLocation(4).WithArguments("MyOrchestrator"),
            BuildDiagnostic().WithLocation(5).WithArguments("MyOrchestrator"),
            BuildDiagnostic().WithLocation(6).WithArguments("MyOrchestrator"),
            BuildDiagnostic().WithLocation(7).WithArguments("MyOrchestrator"),
            BuildDiagnostic().WithLocation(8).WithArguments("MyOrchestrator"),
            BuildDiagnostic().WithLocation(9).WithArguments("MyOrchestrator"),
            BuildDiagnostic().WithLocation(10).WithArguments("MyOrchestrator"),
        ];

        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, expected);
    }

    /// <summary>Only stable bounds and unconditional progress should suppress the warning.</summary>
    [Theory]
    [InlineData("int i = 0; (byte)i < 200; i += 128", "")]
    [InlineData("short i = 0; i < array.Length; i++", "")]
    [InlineData("int i = 0; i < 5; i += step", "step = 0;")]
    [InlineData("int i = 0; i < limit; i++", "limit++;")]
    [InlineData("int i = 0; i < 5; i += this.step", "")]
    [InlineData("int i = 0; i < state.Limit + 0; i++", "state.Limit++;")]
    [InlineData("int retry = 0; retry < 5;", "items?.Add(retry++);")]
    [InlineData("limit++; limit < 5;", "")]
    public async Task UnreliableCounterProgress_ReportsDiagnosticAsync(string header, string body)
    {
        // Arrange
        string code = Wrapper.WrapTaskOrchestrator(@"
using System.Collections.Generic;

public class MyOrchestrator : TaskOrchestrator<List<int>, object>
{
    private readonly int step = 1;
    private int Limit
    {
        get;
        set;
    } = 3;

    public MyOrchestrator()
    {
        this.step = 0;
    }

    public override async Task<object> RunAsync(TaskOrchestrationContext context, List<int> items)
    {
        int[] array = new int[40000];
        int step = 1;
        int limit = 3;
        var state = this;
        {|#0:for|} (" + header + @")
        {
            await context.CallActivityAsync(""Poll"");
            " + body + @"
        }

        return null;
    }
}
");

        // Act and Assert
        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator"));
    }

    /// <summary>Removing an arbitrary item or replenishing a queue is not a reliable drain.</summary>
    [Fact]
    public async Task UnreliableCollectionDrains_ReportDiagnosticsAsync()
    {
        // Arrange
        string code = Wrapper.WrapTaskOrchestrator(@"
using System.Collections.Generic;

public class MyOrchestrator : TaskOrchestrator<Queue<int>, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, Queue<int> queue)
    {
        {|#0:while|} (queue.Count >= 0)
        {
            await context.CallActivityAsync(""Poll"", queue.Dequeue());
        }

        {|#1:while|} (queue.Count != 3)
        {
            await context.CallActivityAsync(""Poll"", queue.Dequeue());
        }

        {|#2:while|} (queue.Count > 0)
        {
            var item = queue.Dequeue();
            await context.CallActivityAsync(""Poll"", item);
            for (int i = 0; i < 1; i++)
            {
                queue.Enqueue(item);
            }
        }

        var pending = new List<int>(queue);
        int absent = -1;
        {|#3:while|} (pending.Count > 0)
        {
            await context.CallActivityAsync(""Poll"", pending[0]);
            pending.Remove(absent);
        }

        return null;
    }
}
");
        DiagnosticResult[] expected =
        [
            BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator"),
            BuildDiagnostic().WithLocation(1).WithArguments("MyOrchestrator"),
            BuildDiagnostic().WithLocation(2).WithArguments("MyOrchestrator"),
            BuildDiagnostic().WithLocation(3).WithArguments("MyOrchestrator"),
        ];

        // Act and Assert
        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, expected);
    }

    /// <summary>Looking up a method or returning a deferred query does not execute it.</summary>
    [Fact]
    public async Task ReflectionAndUnconsumedSelect_NoDiagnosticAsync()
    {
        // Arrange
        string code = Wrapper.WrapTaskOrchestrator(@"
using System.Collections.Generic;
using System.Linq;

public class MyOrchestrator : TaskOrchestrator<int[], object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, int[] input)
    {
        var method = typeof(MyOrchestrator).GetMethod(""Poll"");
        while (input.Length > 0)
        {
            _ = BuildTasks(context, input);
        }

        return null;
    }

    private static IEnumerable<Task> BuildTasks(TaskOrchestrationContext context, int[] input) =>
        input.Select(x => context.CallActivityAsync(""Deferred"", x));

    public async Task Poll(TaskOrchestrationContext context)
    {
        while (true)
        {
            await context.CallActivityAsync(""Poll"");
        }
    }
}
");

        // Act and Assert
        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code);
    }

    /// <summary>WhenAll enumerates the selector even when the sequence is held in a local.</summary>
    [Fact]
    public async Task SplitWhenAll_ReportsDiagnosticAsync()
    {
        // Arrange
        string code = Wrapper.WrapTaskOrchestrator(@"
using System.Collections.Generic;
using System.Linq;

public class MyOrchestrator : TaskOrchestrator<int[], object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, int[] items)
    {
        {|#0:while|} (items.Length > 0)
        {
            var tasks = items.Select(x => context.CallActivityAsync(""Work"", x));
            await Task.WhenAll(tasks);
        }

        {|#1:while|} (true)
        {
            await Task.WhenAll(BuildTasks(context, items));
        }
    }

    private static IEnumerable<Task> BuildTasks(TaskOrchestrationContext context, int[] items) =>
        items.Select(x => context.CallActivityAsync(""Work"", x));
}
");

        // Act and Assert
        await VerifyCS.VerifyDurableTaskAnalyzerAsync(
            code,
            BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator"),
            BuildDiagnostic().WithLocation(1).WithArguments("MyOrchestrator"));
    }

    /// <summary>Only an invoked local function executes the captured callback.</summary>
    [Fact]
    public async Task CapturedCallback_OnlyInvokedLocalFunctionCheckpointsAsync()
    {
        // Arrange
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<bool, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, bool input)
    {
        while (input)
        {
            await context.CallActivityAsync(""Poll"");
            Run(() => context.ContinueAsNew(input));
        }

        {|#0:while|} (!input)
        {
            await context.CallActivityAsync(""Poll"");
            Register(() => context.ContinueAsNew(input));
        }

        return null;
    }

    private static void Run(Action callback)
    {
        void Invoke() => callback();
        Invoke();
    }

    private static void Register(Action callback)
    {
        void Invoke() => callback();
    }
}
");

        // Act and Assert
        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator"));
    }

    /// <summary>Opaque predicates and one-time initializers are not evidence of repeated durable calls.</summary>
    [Fact]
    public async Task OpaqueConditionAndForInitializer_NoDiagnosticAsync()
    {
        // Arrange
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<bool, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, bool input)
    {
        while (ShouldContinue(input))
        {
            await context.CallActivityAsync(""Poll"");
        }

        for (input = await context.CallActivityAsync<bool>(""Initialize""); input;)
        {
            input = false;
        }

        return null;
    }

    private static bool ShouldContinue(bool input) => input;
}
");

        // Act and Assert
        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code);
    }

    /// <summary>Follow an invoked helper into its loop, but do not expand recursive calls indefinitely.</summary>
    [Fact]
    public async Task CalledHelperLoopAndRecursiveLocalFunction_ReportOnceAsync()
    {
        // Arrange
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<int, object>
{
    public override Task<object> RunAsync(TaskOrchestrationContext context, int input) => PollAsync(context, input);

    private static async Task<object> PollAsync(TaskOrchestrationContext context, int input)
    {
        Task StepAsync(int n) => n > 0 ? StepAsync(n - 1) : context.CallActivityAsync(""Work"", input);

        {|#0:while|} (true)
        {
            await StepAsync(input);
        }
    }
}
");

        // Act and Assert
        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator"));
    }

    /// <summary>A local function registered by method group is an orchestrator entry point.</summary>
    [Fact]
    public async Task RegisteredLocalFunction_ReportsDiagnosticAsync()
    {
        // Arrange
        string code = Wrapper.WrapFuncOrchestrator(@"
tasks.AddOrchestratorFunc<string>(""Run"", RunAsync);

async Task<string> RunAsync(TaskOrchestrationContext context)
{
    {|#0:while|} (true)
    {
        await context.CallActivityAsync(""Poll"");
    }
}
");

        // Act and Assert
        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, BuildDiagnostic().WithLocation(0).WithArguments("Run"));
    }

    /// <summary>An iterator checkpoints only when its result is enumerated.</summary>
    [Fact]
    public async Task IteratorCheckpoint_OnlyDiscardedResultReportsDiagnosticAsync()
    {
        // Arrange
        string code = Wrapper.WrapTaskOrchestrator(@"
using System.Collections.Generic;
using System.Linq;

public class MyOrchestrator : TaskOrchestrator<bool, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, bool input)
    {
        {|#0:while|} (input)
        {
            input = await context.CallActivityAsync<bool>(""Poll"");
            _ = Checkpoint(context, input);
        }

        while (!input)
        {
            input = await context.CallActivityAsync<bool>(""Poll"");
            foreach (var item in Checkpoint(context, input))
            {
                _ = item;
            }
        }

        while (true)
        {
            input = await context.CallActivityAsync<bool>(""Poll"");
            _ = Checkpoint(context, input).ToList();
        }
    }

    private static IEnumerable<int> Checkpoint(TaskOrchestrationContext context, bool input)
    {
        context.ContinueAsNew(input);
        yield break;
    }
}
");

        // Act and Assert
        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator"));
    }

    /// <summary>The activity in a local iterator runs only when the sequence is consumed.</summary>
    [Fact]
    public async Task ActivityIterator_OnlyConsumedResultReportsDiagnosticAsync()
    {
        // Arrange
        string code = Wrapper.WrapTaskOrchestrator(@"
using System.Collections.Generic;

public class MyOrchestrator : TaskOrchestrator<bool, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, bool input)
    {
        IEnumerable<Task> Schedule()
        {
            yield return context.CallActivityAsync(""Poll"");
        }

        while (input)
        {
            _ = Schedule();
        }

        {|#0:while|} (true)
        {
            var work = Schedule();
            await Task.WhenAll(work);
        }
    }
}
");

        // Act and Assert
        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator"));
    }

    /// <summary>A for initializer establishes the starting value but does not advance the counter.</summary>
    [Fact]
    public async Task PreviouslyDeclaredForCounter_OnlyMissingProgressReportsDiagnosticAsync()
    {
        // Arrange
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<object, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, object input)
    {
        int i;
        for (i = 0; i < 5; i++)
        {
            await context.CallActivityAsync(""Poll"");
        }

        {|#0:for|} (i = 0; i < 5;)
        {
            await context.CallActivityAsync(""Poll"");
        }

        return null;
    }
}
");

        // Act and Assert
        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator"));
    }

    /// <summary>Only an invoked local function can reset the captured counter during a retry.</summary>
    [Fact]
    public async Task CapturedRetryCounter_OnlyInvokedResetReportsDiagnosticAsync()
    {
        // Arrange
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<object, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, object input)
    {
        int attempt = 0;
        while (attempt < 5)
        {
            void UnusedReset() => attempt = 0;
            await context.CallActivityAsync(""Poll"");
            attempt++;
        }

        int retry = 0;
        void Reset() => retry = 0;
        {|#0:while|} (retry < 5)
        {
            await context.CallActivityAsync(""Poll"");
            retry++;
            Reset();
        }

        return null;
    }
}
");

        // Act and Assert
        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator"));
    }

    /// <summary>Large offsets are safe for short loops, but inclusive integer extrema allow wraparound.</summary>
    [Fact]
    public async Task OffsetCounters_OnlyWraparoundReportsDiagnosticsAsync()
    {
        // Arrange
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<object, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, object input)
    {
        for (int i = 1000; i < 1001; i++)
        {
            await context.CallActivityAsync(""Poll"");
        }

        int limit = 1001;
        for (int i = 1000; i < limit; i++)
        {
            await context.CallActivityAsync(""Poll"");
        }

        for (int i = -1000; i > -1001; i--)
        {
            await context.CallActivityAsync(""Poll"");
        }

        {|#0:for|} (int i = int.MaxValue - 1; i <= int.MaxValue; i++)
        {
            await context.CallActivityAsync(""Poll"");
        }

        {|#1:for|} (int i = int.MinValue + 1; i >= int.MinValue; i--)
        {
            await context.CallActivityAsync(""Poll"");
        }

        return null;
    }
}
");

        // Act and Assert
        await VerifyCS.VerifyDurableTaskAnalyzerAsync(
            code,
            BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator"),
            BuildDiagnostic().WithLocation(1).WithArguments("MyOrchestrator"));
    }

    /// <summary>An inherited entry point dispatches to the concrete override, not unrelated helpers.</summary>
    [Fact]
    public async Task InheritedRunAsync_ReportsOverrideButNotUnusedHelperAsync()
    {
        // Arrange
        string code = Wrapper.WrapTaskOrchestrator(@"
public abstract class Base : TaskOrchestrator<object, object>
{
    public override Task<object> RunAsync(TaskOrchestrationContext context, object input) => this.PollAsync(context);

    protected abstract Task<object> PollAsync(TaskOrchestrationContext context);
}

public class Derived : Base
{
    protected override async Task<object> PollAsync(TaskOrchestrationContext context)
    {
        {|#0:while|} (true)
        {
            await context.CallActivityAsync(""Poll"");
        }
    }

    private static async Task UnusedAsync(TaskOrchestrationContext context)
    {
        while (true)
        {
            await context.CallActivityAsync(""Unused"");
        }
    }
}
");

        // Act and Assert
        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, BuildDiagnostic().WithLocation(0).WithArguments("Derived"));
    }

    /// <summary>An override can skip the checkpoint even if the base helper was inspected before the loop.</summary>
    [Theory]
    [InlineData("", "this.Checkpoint(ctx);")]
    [InlineData("this.Checkpoint(ctx);", "this.Checkpoint(ctx);")]
    [InlineData("Action<TaskOrchestrationContext> checkpoint = this.Checkpoint;", "checkpoint(ctx);")]
    public async Task VirtualCheckpoint_EmptyOverrideReportsBaseLoopAsync(string setup, string checkpointCall)
    {
        // Arrange
        string code = Wrapper.WrapTaskOrchestrator(@"
public class BaseJob : TaskOrchestrator<object, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext ctx, object input)
    {
        " + setup + @"
        {|#0:while|} (true)
        {
            await ctx.CallActivityAsync(""Poll"");
            " + checkpointCall + @"
        }
    }

    protected virtual void Checkpoint(TaskOrchestrationContext ctx) => ctx.ContinueAsNew(null);
}

public class Job : BaseJob
{
    protected override void Checkpoint(TaskOrchestrationContext ctx)
    {
    }
}
");

        // Act and Assert
        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, BuildDiagnostic().WithLocation(0).WithArguments("BaseJob"));
    }

    /// <summary>Explicit base calls and sealed overrides both have a known checkpoint implementation.</summary>
    [Fact]
    public async Task VirtualCheckpoint_ExplicitBaseAndSealedOverrideDoNotReportAsync()
    {
        // Arrange
        string code = Wrapper.WrapTaskOrchestrator(@"
public abstract class BaseJob : TaskOrchestrator<object, object>
{
    protected virtual void Checkpoint(TaskOrchestrationContext ctx) => ctx.ContinueAsNew(null);
}

public class ExplicitBaseJob : BaseJob
{
    public override async Task<object> RunAsync(TaskOrchestrationContext ctx, object input)
    {
        while (true)
        {
            await ctx.CallActivityAsync(""Poll"");
            base.Checkpoint(ctx);
            this.Checkpoint(ctx);
        }
    }

    protected override void Checkpoint(TaskOrchestrationContext ctx)
    {
    }
}

public class SealedOverrideJob : BaseJob
{
    public override async Task<object> RunAsync(TaskOrchestrationContext ctx, object input)
    {
        while (true)
        {
            await ctx.CallActivityAsync(""Poll"");
            this.Checkpoint(ctx);
        }
    }

    protected sealed override void Checkpoint(TaskOrchestrationContext ctx) => ctx.ContinueAsNew(null);
}
");

        // Act and Assert
        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code);
    }

    /// <summary>Only a checkpoint on an evaluated right operand can suppress the warning.</summary>
    [Theory]
    [InlineData("false &&", "true &&")]
    [InlineData("true ||", "false ||")]
    public async Task ShortCircuit_OnlySkippedCheckpointReportsDiagnosticAsync(string skipped, string evaluated)
    {
        // Arrange
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<bool, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext context, bool input)
    {
        {|#0:while|} (input)
        {
            input = await context.CallActivityAsync<bool>(""Poll"");
            _ = " + skipped + @" TryCheckpoint(context);
        }

        while (true)
        {
            await context.CallActivityAsync(""Poll"");
            _ = " + evaluated + @" TryCheckpoint(context);
        }
    }

    private static bool TryCheckpoint(TaskOrchestrationContext context)
    {
        context.ContinueAsNew(null);
        return true;
    }
}
");

        // Act and Assert
        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator"));
    }

    /// <summary>Visiting the other side of a recursive call cycle first must not hide the loop's activity.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("await AAsync(ctx, true);")]
    public async Task MutuallyRecursiveHelpers_ReportRegardlessOfCallOrderAsync(string firstCall)
    {
        // Arrange
        string code = Wrapper.WrapTaskOrchestrator(@"
public class MyOrchestrator : TaskOrchestrator<object, object>
{
    public override async Task<object> RunAsync(TaskOrchestrationContext ctx, object input)
    {
        " + firstCall + @"
        {|#0:while|} (true)
        {
            await BAsync(ctx);
        }
    }

    private static async Task AAsync(TaskOrchestrationContext ctx, bool recurse)
    {
        if (recurse)
        {
            await BAsync(ctx);
        }

        await ctx.CallActivityAsync(""Poll"");
    }

    private static Task BAsync(TaskOrchestrationContext ctx) => AAsync(ctx, false);
}
");

        // Act and Assert
        await VerifyCS.VerifyDurableTaskAnalyzerAsync(code, BuildDiagnostic().WithLocation(0).WithArguments("MyOrchestrator"));
    }

    static DiagnosticResult BuildDiagnostic()
    {
        return VerifyCS.Diagnostic(ContinueAsNewOrchestrationAnalyzer.DiagnosticId);
    }
}
