using System.Text;

// Native acceptance only. The nonce-marked working directory is the sole file
// target. This fixture accepts no save path, opens no listener, and exits on EOF.
internal static class CustomTemplateFixture
{
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is not [_, "Synthetic World With Spaces", var nonce, "console" or "file"] ||
            !Guid.TryParseExact(nonce, "N", out var identifier) || identifier == Guid.Empty ||
            !Console.IsInputRedirected)
            return 2;

        var marker = new FileInfo(".synthetic-custom-template");
        if (!marker.Exists || marker.Length != nonce.Length ||
            (marker.Attributes & FileAttributes.ReparsePoint) != 0 || File.ReadAllText(marker.FullName) != nonce)
            return 3;

        var mode = args[3];
        using var fileOutput = mode == "file" ? new StreamWriter(new FileStream(
            Path.Combine("logs", "fixture.log"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true } : null;
        var output = (TextWriter?)fileOutput ?? Console.Out;
        using var lifetime = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        Console.Error.WriteLine("synthetic stderr startup");
        output.WriteLine("synthetic startup " + mode);
        try
        {
            while (await Console.In.ReadLineAsync(lifetime.Token) is { } command)
            {
                switch (command)
                {
                    case "fixture first":
                        output.WriteLine("synthetic echo first");
                        break;
                    case "fixture later":
                        output.WriteLine("synthetic echo later");
                        break;
                    case "fixture stale":
                        output.WriteLine("synthetic unexpected stale command");
                        break;
                    case "fixture overlong":
                        output.WriteLine("synthetic oversized line " + string.Concat(Enumerable.Repeat("payload content ", 3000)));
                        break;
                    case "fixture stop":
                        output.WriteLine("synthetic graceful exit");
                        using (var receipt = new StreamWriter(new FileStream($"{mode}.stopped", FileMode.CreateNew, FileAccess.Write)))
                            receipt.Write(nonce);
                        return 0;
                    default:
                        output.WriteLine("synthetic unrecognized command");
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        return 4;
    }
}
