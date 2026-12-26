// 読取専用プロトコルを、Docker やネットワークを使わずに試験します。
if (args is ["score-session", var behavior, .. var payload])
{
    Console.Write("ready\n");
    var index = 0;
    while (Console.ReadLine() is { } request)
    {
        ++index;
        if (behavior == "disconnect") return 0;
        if (behavior == "timeout") continue;
        var ticks = (behavior == "max-payload" ? DateTimeOffset.MaxValue : DateTimeOffset.UnixEpoch.AddSeconds(index)).UtcDateTime.Ticks;
        var wire = $"{ticks}:{(payload.Length == 1 ? payload[0] : Convert.ToBase64String(behavior == "max-payload" ? new byte[65507] : [(byte)index]))}";
        var reply = behavior switch
        {
            "foreign" => "other " + wire,
            "invalid" => request + $" {ticks}:##",
            "missing-timestamp" => request + " AQ==",
            "invalid-timestamp" => request + " bad:AQ==",
            "out-of-range-timestamp" => request + " 9999999999999999999:AQ==",
            "overlong-timestamp" => request + " 00000000000000000001:AQ==",
            "empty-payload" => request + $" {ticks}:",
            "oversize" => request + $" {ticks}:" + new string('A', 88000),
            _ => request + " " + wire,
        };
        Console.Write(reply + "\n");
    }
    return 0;
}
// 照会されない契約を調べる試験では、呼び出しを記録して直ちに失敗させます。
if (Environment.GetEnvironmentVariable("DUCK_TEST_FAIL_DOCKER_ON_CALL") is { } marker)
{
    await File.AppendAllTextAsync(marker, "called\n");
    return 97;
}

if (args is ["context", "show"])
{
    Console.WriteLine("desktop-linux");
    return 0;
}

if (args.Length >= 3 && args[0] == "--context" && args[2] == "info")
{
    Console.WriteLine(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "engine-id.txt")));
    return 0;
}

Console.Error.WriteLine("Unsupported fake Docker CLI invocation.");
return 2;
