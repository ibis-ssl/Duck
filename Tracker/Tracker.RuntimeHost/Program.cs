using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tracker.RuntimeHost;
using Tracker.Diagnostics.Mcap;

if (RuntimeIdentityControlRelay.IsRelayCommand(args))
{
    using var relayCancellation = new CancellationTokenSource();
    ConsoleCancelEventHandler cancelRelay = (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        relayCancellation.Cancel();
    };
    Console.CancelKeyPress += cancelRelay;
    try
    {
        Environment.ExitCode = await RuntimeIdentityControlRelay.RunAsync(
            Console.In, Console.Out, RuntimeIdentityControlSocket.DefaultPath, relayCancellation.Token);
    }
    finally
    {
        Console.CancelKeyPress -= cancelRelay;
    }
}
else
{
    var (inspection, hostArguments) = RuntimeHostConfigurationInspection.Parse(args);
    if (inspection == ConfigInspectionKind.Invalid)
    {
        Console.Error.WriteLine("RuntimeHost: config check または config explain --key VisionReceiver:Port を先頭に置き、起動引数には値を指定してください。");
        Environment.ExitCode = 2;
        return;
    }

    using var inspectionCancellation = inspection == ConfigInspectionKind.None ? null : new CancellationTokenSource();
    ConsoleCancelEventHandler? cancelInspection = null;
    if (inspectionCancellation is not null)
    {
        cancelInspection = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            inspectionCancellation.Cancel();
        };
        Console.CancelKeyPress += cancelInspection;
    }

    HostApplicationBuilder builder;
    IHost host;
    Lazy<McapDiagnosticsLoggerProvider> diagnosticsLogProvider;
    try
    {
        builder = await RuntimeHostYaml.CreateBuilderAsync(
            hostArguments, inspectionCancellation?.Token ?? CancellationToken.None);
        builder.Services.AddRuntimeHost(builder.Configuration);
        if (RuntimeVisionDiagnosticsHttpService.IsEnabled(builder.Configuration))
        {
            RuntimeHostConfigurationInspection.ValidateDiagnosticsPort(builder.Configuration);
            builder.Services.AddHostedService<RuntimeVisionDiagnosticsHttpService>();
        }

        var diagnosticsDirectory = builder.Configuration["Tracker:Diagnostics:DirectoryPath"];
        var matchLoopRunId = builder.Configuration["Testing:Diagnostics:MatchLoop:RunId"];
        var completedFileName = builder.Configuration["Tracker:Diagnostics:CompletedFileName"];
        diagnosticsLogProvider = new(() =>
            new McapDiagnosticsLoggerProvider(diagnosticsDirectory, matchLoopRunId: matchLoopRunId,
                completedFileName: completedFileName));
        builder.Services.AddSingleton<IMatchLoopDiagnosticWriter>(new HostOwnedMatchLoopWriter(diagnosticsLogProvider));

        // ログレベルなどの設定は Build 時に初めて検証されます。
        host = builder.Build();
        if (inspectionCancellation is not null)
        {
            using (host)
            {
                inspectionCancellation.Token.ThrowIfCancellationRequested();
                RuntimeHostConfigurationInspection.WriteResult(inspection, builder.Configuration, Console.Out);
            }
            return;
        }
    }
    catch (OperationCanceledException) when (inspectionCancellation?.IsCancellationRequested == true)
    {
        Console.Error.WriteLine("RuntimeHost: 設定の確認を中止しました。");
        Environment.ExitCode = 130;
        return;
    }
    catch (InvalidDataException ex) when (ex.Message == RuntimeHostYaml.MovedModeMessage)
    {
        Console.Error.WriteLine(RuntimeHostYaml.MovedModeMessage);
        Environment.ExitCode = 2;
        return;
    }
    catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or ArgumentException
        or FormatException or IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine("RuntimeHost: 設定を読み込めません。YAML、プロファイル、上書き指定を確認してください。");
        Environment.ExitCode = inspectionCancellation is not null
            && ex is (IOException or UnauthorizedAccessException)
            && ex is not InvalidDataException ? 1 : 2;
        return;
    }
    catch (Exception) when (inspectionCancellation is not null)
    {
        // 確認結果に例外本文や入力原文を出さない。
        Console.Error.WriteLine("RuntimeHost: 設定の確認を実行できません。");
        Environment.ExitCode = 1;
        return;
    }
    finally
    {
        if (cancelInspection is not null)
        {
            Console.CancelKeyPress -= cancelInspection;
        }
    }

    await McapDiagnosticsHostRunner.RunAsync(
        host.Services.GetRequiredService<ILoggerFactory>(),
        diagnosticsLogProvider.Value,
        host.Services.GetRequiredService<McapHostExecutionFailure>(),
        () => RuntimeMatchRecordingHostRunner.RunAsync(host));
}

// The runner completes MCAP after host disposal; DI must not dispose the owning provider first.
file sealed class HostOwnedMatchLoopWriter(Lazy<McapDiagnosticsLoggerProvider> provider) : IMatchLoopDiagnosticWriter
{
    /// <inheritdoc/>
    public string WriterGeneration => provider.Value.WriterGeneration;

    /// <inheritdoc/>
    public bool TryWriteMatchLoopDiagnostic(ReadOnlyMemory<byte> payload, DateTimeOffset observedAtUtc) =>
        provider.Value.TryWriteMatchLoopDiagnostic(payload, observedAtUtc);

    /// <inheritdoc/>
    public MatchLoopRecordWriteResult TryWriteMatchLoopRecord(MatchLoopRecordId recordId,
        ReadOnlyMemory<byte> payload, DateTimeOffset observedAtUtc) =>
        provider.Value.TryWriteMatchLoopRecord(recordId, payload, observedAtUtc);

    /// <inheritdoc/>
    public bool TryGetMatchLoopRecordReceipt(MatchLoopRecordId recordId, out string payloadSha256) =>
        provider.Value.TryGetMatchLoopRecordReceipt(recordId, out payloadSha256);
}
