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
    HostApplicationBuilder builder;
    IHost host;
    try
    {
        builder = Host.CreateApplicationBuilder(args);
        await RuntimeHostYaml.ConfigureAsync(builder, args);
        builder.Services.AddRuntimeHost(builder.Configuration);
        if (RuntimeVisionDiagnosticsHttpService.IsEnabled(builder.Configuration))
        {
            builder.Services.AddHostedService<RuntimeVisionDiagnosticsHttpService>();
        }

        // ログレベルなどの設定は Build 時に初めて検証されます。
        host = builder.Build();
    }
    catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or ArgumentException
        or FormatException or IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine("RuntimeHost: 設定を読み込めません。YAML、プロファイル、上書き指定を確認してください。");
        Environment.ExitCode = 2;
        return;
    }

    var diagnosticsLogProvider = new McapDiagnosticsLoggerProvider(builder.Configuration["Tracker:Diagnostics:DirectoryPath"]);
    await McapDiagnosticsHostRunner.RunAsync(
        host.Services.GetRequiredService<ILoggerFactory>(),
        diagnosticsLogProvider,
        host.Services.GetRequiredService<McapHostExecutionFailure>(),
        () => RuntimeMatchRecordingHostRunner.RunAsync(host));
}
