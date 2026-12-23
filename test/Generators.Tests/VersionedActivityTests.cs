// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.Azure.Functions.Worker;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Microsoft.CodeAnalysis.Text;
using Microsoft.DurableTask.Generators.Tests.Utils;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.DurableTask.Generators.Tests;

public class VersionedActivityTests
{
    const string GeneratedClassName = "GeneratedDurableTaskExtensions";
    const string GeneratedFileName = $"{GeneratedClassName}.cs";

    [Fact]
    public Task Standalone_LiteralVersionedActivity_PreservesCommasAndWhitespace()
    {
        string code = @"
using System.Threading.Tasks;
using Microsoft.DurableTask;

[DurableTask(""InvoiceActivity"", Version = "" v1,v2 "")]
class InvoiceActivity : TaskActivity<int, string>
{
    public override Task<string> RunAsync(TaskActivityContext context, int input) => Task.FromResult(string.Empty);
}";

        string expectedOutput = TestHelpers.WrapAndFormat(
            GeneratedClassName,
            methodList: @"
/// <summary>
/// Calls the <see cref=""InvoiceActivity""/> activity.
/// </summary>
/// <remarks>Stamps version <c> v1,v2 </c> on the activity call. A non-null <paramref name=""options""/>.Version overrides this baked version.</remarks>
/// <inheritdoc cref=""TaskOrchestrationContext.CallActivityAsync(TaskName, object?, TaskOptions?)""/>
public static Task<string> CallInvoiceActivityAsync(this TaskOrchestrationContext ctx, int input, TaskOptions? options = null)
{
    return ctx.CallActivityAsync<string>(""InvoiceActivity"", input, ApplyGeneratedActivityVersion(options, "" v1,v2 ""));
}

static TaskOptions? ApplyGeneratedActivityVersion(TaskOptions? options, string version)
{
    // Caller-supplied options.Version is preserved as-is — the explicit value wins. Otherwise we
    // stamp the version that the generated helper was emitted for.
    if (options is null)
    {
        return new TaskOptions
        {
            Version = version,
        };
    }

    return options.Version is not null
        ? options
        : new TaskOptions(options) { Version = version };
}

internal static DurableTaskRegistry AddAllGeneratedTasks(this DurableTaskRegistry builder)
{
    builder.AddActivity<InvoiceActivity>();
    return builder;
}");

        return TestHelpers.RunTestAsync<DurableTaskSourceGenerator>(
            GeneratedFileName,
            code,
            expectedOutput,
            isDurableFunctions: false);
    }

    [Fact]
    public Task Standalone_MultiVersionedActivity_GeneratesVersionParameterHelper()
    {
        string code = @"
using System.Threading.Tasks;
using Microsoft.DurableTask;

[DurableTask(""ProcessInvoice"", Versions = ""v1,v2\""&"")]
class ProcessInvoice : TaskActivity<int?, string>
{
    public override Task<string> RunAsync(TaskActivityContext context, int? input) => Task.FromResult(string.Empty);
}";

        string expectedOutput = TestHelpers.WrapAndFormat(
            GeneratedClassName,
            methodList: @"
/// <summary>
/// Calls the <see cref=""ProcessInvoice""/> activity.
/// </summary>
/// <remarks>Stamps the supplied <paramref name=""version""/> or the version in <paramref name=""options""/> if set. The effective version must be one of: v1, v2&quot;&amp;.</remarks>
/// <param name=""version"">The declared task version to stamp on the call. Must be one of: v1, v2&quot;&amp;.</param>
/// <inheritdoc cref=""TaskOrchestrationContext.CallActivityAsync(TaskName, object?, TaskOptions?)""/>
public static Task<string> CallProcessInvoiceAsync(this TaskOrchestrationContext ctx, int? input, string version, TaskOptions? options = null)
{
    string effectiveVersion = options?.Version?.Version ?? version;
    if (!(string.Equals(effectiveVersion, ""v1"", StringComparison.OrdinalIgnoreCase) || string.Equals(effectiveVersion, ""v2\""&"", StringComparison.OrdinalIgnoreCase)))
    {
        throw new ArgumentException(
            ""Version '"" + effectiveVersion + ""' is not a declared version of activity 'ProcessInvoice'. Declared versions: v1, v2\""&."",
            options?.Version is null ? nameof(version) : nameof(options));
    }

    return ctx.CallActivityAsync<string>(""ProcessInvoice"", input, ApplyGeneratedActivityVersion(options, version));
}

static TaskOptions? ApplyGeneratedActivityVersion(TaskOptions? options, string version)
{
    // Caller-supplied options.Version is preserved as-is — the explicit value wins. Otherwise we
    // stamp the version that the generated helper was emitted for.
    if (options is null)
    {
        return new TaskOptions
        {
            Version = version,
        };
    }

    return options.Version is not null
        ? options
        : new TaskOptions(options) { Version = version };
}

internal static DurableTaskRegistry AddAllGeneratedTasks(this DurableTaskRegistry builder)
{
    builder.AddActivity<ProcessInvoice>();
    return builder;
}");

        return TestHelpers.RunTestAsync<DurableTaskSourceGenerator>(
            GeneratedFileName,
            code,
            expectedOutput,
            isDurableFunctions: false);
    }

    [Fact]
    public Task Standalone_InvalidVersionArguments_ReportsDiagnosticsAndSkipsInvalidTasks()
    {
        // Arrange
        string code = """
            using System.Threading.Tasks;
            using Microsoft.DurableTask;

            [DurableTask(Version = "v1", {|#0:Versions = "v2,v3"|})]
            class ConflictingWorkflow : TaskOrchestrator<int, string>
            {
                public override Task<string> RunAsync(TaskOrchestrationContext context, int input) => Task.FromResult(string.Empty);
            }

            [DurableTask({|#1:Versions = "v1, ,v2"|})]
            class InvalidActivity : TaskActivity<int, string>
            {
                public override Task<string> RunAsync(TaskActivityContext context, int input) => Task.FromResult(string.Empty);
            }

            [DurableTask]
            class ValidActivity : TaskActivity<int, string>
            {
                public override Task<string> RunAsync(TaskActivityContext context, int input) => Task.FromResult(string.Empty);
            }
            """;

        string expectedOutput = TestHelpers.WrapAndFormat(
            GeneratedClassName,
            methodList: @"
/// <summary>
/// Calls the <see cref=""ValidActivity""/> activity.
/// </summary>
/// <inheritdoc cref=""TaskOrchestrationContext.CallActivityAsync(TaskName, object?, TaskOptions?)""/>
public static Task<string> CallValidActivityAsync(this TaskOrchestrationContext ctx, int input, TaskOptions? options = null)
{
    return ctx.CallActivityAsync<string>(""ValidActivity"", input, options);
}

internal static DurableTaskRegistry AddAllGeneratedTasks(this DurableTaskRegistry builder)
{
    builder.AddActivity<ValidActivity>();
    return builder;
}");

        // Act and assert: both invalid declarations are diagnosed, and only the valid task is emitted.
        return new CSharpSourceGeneratorVerifier<DurableTaskSourceGenerator>.Test
        {
            TestState =
            {
                Sources = { code },
                GeneratedSources =
                {
                    (typeof(DurableTaskSourceGenerator), GeneratedFileName, SourceText.From(expectedOutput, System.Text.Encoding.UTF8, SourceHashAlgorithm.Sha256)),
                },
                ExpectedDiagnostics =
                {
                    new DiagnosticResult("DURABLE3006", DiagnosticSeverity.Error).WithLocation(0).WithArguments("ConflictingWorkflow"),
                    new DiagnosticResult("DURABLE3005", DiagnosticSeverity.Error).WithLocation(1).WithArguments("InvalidActivity"),
                },
                AdditionalReferences = { typeof(TaskActivityContext).Assembly },
            },
        }.RunAsync();
    }

    [Fact]
    public Task Standalone_MultiVersionedActivities_GenerateVersionQualifiedHelpersOnly()
    {
        string code = @"
using System.Threading.Tasks;
using Microsoft.DurableTask;

[DurableTask(""InvoiceActivity"", Version = ""v1"")]
class InvoiceActivityV1 : TaskActivity<int, string>
{
    public override Task<string> RunAsync(TaskActivityContext context, int input) => Task.FromResult(string.Empty);
}

[DurableTask(""InvoiceActivity"", Version = ""v2"")]
class InvoiceActivityV2 : TaskActivity<int, string>
{
    public override Task<string> RunAsync(TaskActivityContext context, int input) => Task.FromResult(string.Empty);
}";

        string expectedOutput = TestHelpers.WrapAndFormat(
            GeneratedClassName,
            methodList: @"
/// <summary>
/// Calls the <see cref=""InvoiceActivityV1""/> activity.
/// </summary>
/// <remarks>Stamps version <c>v1</c> on the activity call. A non-null <paramref name=""options""/>.Version overrides this baked version.</remarks>
/// <inheritdoc cref=""TaskOrchestrationContext.CallActivityAsync(TaskName, object?, TaskOptions?)""/>
public static Task<string> CallInvoiceActivityV1Async(this TaskOrchestrationContext ctx, int input, TaskOptions? options = null)
{
    return ctx.CallActivityAsync<string>(""InvoiceActivity"", input, ApplyGeneratedActivityVersion(options, ""v1""));
}

/// <summary>
/// Calls the <see cref=""InvoiceActivityV2""/> activity.
/// </summary>
/// <remarks>Stamps version <c>v2</c> on the activity call. A non-null <paramref name=""options""/>.Version overrides this baked version.</remarks>
/// <inheritdoc cref=""TaskOrchestrationContext.CallActivityAsync(TaskName, object?, TaskOptions?)""/>
public static Task<string> CallInvoiceActivityV2Async(this TaskOrchestrationContext ctx, int input, TaskOptions? options = null)
{
    return ctx.CallActivityAsync<string>(""InvoiceActivity"", input, ApplyGeneratedActivityVersion(options, ""v2""));
}

static TaskOptions? ApplyGeneratedActivityVersion(TaskOptions? options, string version)
{
    // Caller-supplied options.Version is preserved as-is — the explicit value wins. Otherwise we
    // stamp the version that the generated helper was emitted for.
    if (options is null)
    {
        return new TaskOptions
        {
            Version = version,
        };
    }

    return options.Version is not null
        ? options
        : new TaskOptions(options) { Version = version };
}

internal static DurableTaskRegistry AddAllGeneratedTasks(this DurableTaskRegistry builder)
{
    builder.AddActivity<InvoiceActivityV1>();
    builder.AddActivity<InvoiceActivityV2>();
    return builder;
}");

        return TestHelpers.RunTestAsync<DurableTaskSourceGenerator>(
            GeneratedFileName,
            code,
            expectedOutput,
            isDurableFunctions: false);
    }

    [Fact]
    public Task Standalone_DuplicateLogicalNameAndVersion_ReportsDiagnostic()
    {
        string code = @"
using System.Threading.Tasks;
using Microsoft.DurableTask;

[DurableTask(""InvoiceActivity"", Version = ""v1"")]
class InvoiceActivityV1 : TaskActivity<int, string>
{
    public override Task<string> RunAsync(TaskActivityContext context, int input) => Task.FromResult(string.Empty);
}

[DurableTask(""InvoiceActivity"", Version = ""v1"")]
class InvoiceActivityV1Duplicate : TaskActivity<int, string>
{
    public override Task<string> RunAsync(TaskActivityContext context, int input) => Task.FromResult(string.Empty);
}";

        string expectedOutput = TestHelpers.WrapAndFormat(
            GeneratedClassName,
            methodList: @"
/// <summary>
/// Calls the <see cref=""InvoiceActivityV1""/> activity.
/// </summary>
/// <remarks>Stamps version <c>v1</c> on the activity call. A non-null <paramref name=""options""/>.Version overrides this baked version.</remarks>
/// <inheritdoc cref=""TaskOrchestrationContext.CallActivityAsync(TaskName, object?, TaskOptions?)""/>
public static Task<string> CallInvoiceActivityAsync(this TaskOrchestrationContext ctx, int input, TaskOptions? options = null)
{
    return ctx.CallActivityAsync<string>(""InvoiceActivity"", input, ApplyGeneratedActivityVersion(options, ""v1""));
}

static TaskOptions? ApplyGeneratedActivityVersion(TaskOptions? options, string version)
{
    // Caller-supplied options.Version is preserved as-is — the explicit value wins. Otherwise we
    // stamp the version that the generated helper was emitted for.
    if (options is null)
    {
        return new TaskOptions
        {
            Version = version,
        };
    }

    return options.Version is not null
        ? options
        : new TaskOptions(options) { Version = version };
}

internal static DurableTaskRegistry AddAllGeneratedTasks(this DurableTaskRegistry builder)
{
    builder.AddActivity<InvoiceActivityV1>();
    return builder;
}");

        DiagnosticResult expected = new DiagnosticResult("DURABLE3003", DiagnosticSeverity.Error)
            .WithSpan("/0/Test0.cs", 11, 14, 11, 31)
            .WithArguments("InvoiceActivity", "v1");

        CSharpSourceGeneratorVerifier<DurableTaskSourceGenerator>.Test test = new()
        {
            TestState =
            {
                Sources = { code },
                GeneratedSources =
                {
                    (typeof(DurableTaskSourceGenerator), GeneratedFileName, SourceText.From(expectedOutput, System.Text.Encoding.UTF8, SourceHashAlgorithm.Sha256)),
                },
                ExpectedDiagnostics = { expected },
                AdditionalReferences =
                {
                    typeof(TaskActivityContext).Assembly,
                },
            },
        };

        return test.RunAsync();
    }

    [Fact]
    public Task AzureFunctions_ClassBasedActivities_DuplicateLogicalNameAcrossVersions_ReportsDiagnostic()
    {
        string code = @"
using System.Threading.Tasks;
using Microsoft.Azure.Functions.Worker;
using Microsoft.DurableTask;
using Microsoft.Extensions.DependencyInjection;

namespace MyFunctions
{
    [DurableTask(""PaymentActivity"", Version = ""v1"")]
    class PaymentActivityV1 : TaskActivity<int, string>
    {
        public override Task<string> RunAsync(TaskActivityContext context, int input) => Task.FromResult(string.Empty);
    }

    [DurableTask(""PaymentActivity"", Version = ""v2"")]
    class PaymentActivityV2 : TaskActivity<int, string>
    {
        public override Task<string> RunAsync(TaskActivityContext context, int input) => Task.FromResult(string.Empty);
    }
}";

        DiagnosticResult firstExpected = new DiagnosticResult("DURABLE3004", DiagnosticSeverity.Error)
            .WithSpan("/0/Test0.cs", 9, 18, 9, 35)
            .WithArguments("PaymentActivity");
        DiagnosticResult secondExpected = new DiagnosticResult("DURABLE3004", DiagnosticSeverity.Error)
            .WithSpan("/0/Test0.cs", 15, 18, 15, 35)
            .WithArguments("PaymentActivity");

        CSharpSourceGeneratorVerifier<DurableTaskSourceGenerator>.Test test = new()
        {
            TestState =
            {
                Sources = { code },
                ExpectedDiagnostics = { firstExpected, secondExpected },
                AdditionalReferences =
                {
                    typeof(TaskActivityContext).Assembly,
                    typeof(FunctionAttribute).Assembly,
                    typeof(FunctionContext).Assembly,
                    typeof(ActivityTriggerAttribute).Assembly,
                    typeof(ActivatorUtilities).Assembly,
                },
            },
        };

        return test.RunAsync();
    }
}
