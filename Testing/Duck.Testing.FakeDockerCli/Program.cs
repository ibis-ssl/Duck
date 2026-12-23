// 読取専用プロトコルを、Docker やネットワークを使わずに試験します。
if (args is ["score-session", var behavior])
{
    Console.Write("ready\n");
    var index = 0;
    while (Console.ReadLine() is { } request)
    {
        ++index;
        if (behavior == "disconnect") return 0;
        if (behavior == "timeout") continue;
        var reply = behavior switch
        {
            "foreign" => "other AQ==",
            "invalid" => request + " ##",
            "oversize" => request + " " + new string('A', 88000),
            _ => request + " " + Convert.ToBase64String([(byte)index]),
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
