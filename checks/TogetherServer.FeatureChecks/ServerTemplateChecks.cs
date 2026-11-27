using System.Text;
using System.Text.Json.Nodes;
using TogetherServer;

namespace TogetherServer.FeatureChecks;

internal static class ServerTemplateChecks
{
    internal static async Task RunAsync()
    {
        var examplePath = Path.Combine("templates", "example-console.server-template.json");
        var sourceBytes = await File.ReadAllBytesAsync(examplePath);
        var sourceJson = Encoding.UTF8.GetString(sourceBytes);
        using var example = new MemoryStream(sourceBytes, writable: false);
        var template = await ServerTemplate.ReadAsync(example);
        Require(template.Id == "example-console" && template.AdditionalPorts.Single().Family == "Any",
            "the checked-in example failed or lost its default port family");
        Require(ServerTemplate.Parse(template.ToPortableJson()).ToPortableJson().SequenceEqual(template.ToPortableJson()),
            "a portable import/export round trip changed the definition");
        var bound = template.BindToWorkingDirectory(Path.Combine(Path.GetTempPath(), "Working {gamePort} Specimen"));
        var save = Path.Combine(Path.GetTempPath(), "Save Specimen With Spaces");
        var argv = bound.ExpandArguments(44101, save, "World With Spaces");
        Require(argv.SequenceEqual(new[] { "--port", "44101", $"--config={bound.WorkingDirectory}/server.ini",
            "--save-directory", save, "--world", "World With Spaces", "--label", "Example world with spaces" }),
            "placeholder expansion changed token boundaries, used a stale game port, or applied recursive substitution");
        var portable = Encoding.UTF8.GetString(bound.Template.ToPortableJson());
        Require(!portable.Contains("Working {gamePort} Specimen", StringComparison.Ordinal) &&
            !portable.Contains("Save Specimen With Spaces", StringComparison.Ordinal) &&
            !portable.Contains("World With Spaces", StringComparison.Ordinal), "owner binding leaked into portable export");

        foreach (var invalidJson in new[] { "[]", "{}", "null", sourceJson + " {}", "// Comment\n" + sourceJson,
                     sourceJson.Replace("\"id\":", "\"id\": \"duplicate\", \"\\u0069d\":", StringComparison.Ordinal),
                     sourceJson.Replace("\"name\":", "\"Name\":", StringComparison.Ordinal),
                     sourceJson.Replace("\"protocol\":", "\"protocol\": \"TCP\", \"protocol\":", StringComparison.Ordinal),
                     sourceJson.Replace("\"protocol\":", "\"ownerPath\": null, \"protocol\":", StringComparison.Ordinal),
                     sourceJson.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 1.0", StringComparison.Ordinal) })
            Reject(() => ServerTemplate.Parse(Encoding.UTF8.GetBytes(invalidJson)), "a malformed or ambiguous template was accepted");
        var withBom = new byte[] { 0xef, 0xbb, 0xbf }.Concat(sourceBytes).ToArray();
        Require(ServerTemplate.Parse(withBom).Id == template.Id, "a UTF-8 BOM changed template decoding");
        Reject(() => ServerTemplate.Parse([0xff, 0xfe, 0x7b, 0]), "invalid UTF-8 was accepted");
        var padded = sourceBytes.Concat(Enumerable.Repeat((byte)' ', ServerTemplate.MaxFileBytes - sourceBytes.Length)).ToArray();
        using var maxSize = new MemoryStream(padded);
        Require((await ServerTemplate.ReadAsync(maxSize)).Id == template.Id, "a bounded template at the input cap was rejected");
        using var oversized = new MemoryStream(padded.Concat(new byte[] { (byte)' ' }).ToArray());
        try
        {
            await ServerTemplate.ReadAsync(oversized);
            throw new InvalidOperationException("an oversized streamed template was accepted");
        }
        catch (ArgumentException) { }
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        try
        {
            await ServerTemplate.ReadAsync(example, cancelled.Token);
            throw new InvalidOperationException("template reading ignored cancellation");
        }
        catch (OperationCanceledException) { }

        var extra = JsonNode.Parse(sourceJson)!.AsObject();
        foreach (var field in new[] { "executablePath", "workingDirectory", "worldDirectory", "environment", "script", "managementPassword" })
        {
            extra[field] = "synthetic property";
            Reject(() => ServerTemplate.Parse(Encoding.UTF8.GetBytes(extra.ToJsonString())), "an owner-only binding property was imported");
            extra.Remove(field);
        }

        foreach (var invalid in new[]
        {
            template with { SchemaVersion = 2 },
            template with { Id = "CON.example" },
            template with { Name = "Example\u202eName" },
            template with { Arguments = Enumerable.Repeat("argument", 33).ToArray() },
            template with { Arguments = [new string('x', 513)] },
            template with { Arguments = Enumerable.Repeat(new string('é', 512), 32).ToArray() },
            template with { DefaultGamePort = 1023 },
            template with { PrimaryProtocol = "Udp" },
            template with { StatusProtocol = "A2S" },
            template with { AdditionalPorts = [new("TCP", template.DefaultGamePort, "Duplicate")] },
            template with { AdditionalPorts = [new("UDP", 44200, "Any"), new("UDP", 44200, "v6", "IPv6")] },
            template with { LogSource = "File" },
            template with { LogFile = "example.log" },
            template with { CommandTransport = "None" },
            template with { StopCommand = "shutdown\r\nsecond-line" },
            template with { StopCommand = "exit; shutdown" },
            template with { StopCommand = "exit {gamePort}" },
            template with { DefaultManagementPort = 44003 },
            template with { SourceUrl = "https://owner:synthetic@example.invalid/reference" },
            template with { SourceUrl = "https://example.invalid/reference?key=synthetic" }
        }) Reject(invalid.Validate, "an invalid template definition was accepted");

        foreach (var path in new[] { "../example.log", "logs/../example.log", @"C:\logs\example.log",
                     "/logs/example.log", "logs/ NUL .txt", "logs/NUL.txt", "logs./example.log", "logs//example.log",
                     "logs/example.log:hidden", @"logs\example.log", "logs/COM¹.txt" })
            Reject((template with { LogSource = "File", LogFile = path }).Validate, "a non-portable log path was accepted");
        (template with { LogSource = "File", LogFile = "logs/server output.log",
            SourceUrl = "https://example.invalid/reference", TestedVersion = "example-1.2.3" }).Validate();

        foreach (var argument in new[] { @"--file=C:\example.ini", "D:relative.ini", "--file=/example.ini",
                     "--file=logs/../example.ini", "--file=logs/.../example.ini", "@D:example.ini", "--file=../example.ini", "--file={saveDirectory}/../example.ini",
                     "--file={workingDirectory}Other/example.ini", "--file=before/{saveDirectory}/example.ini",
                     "{workingDirectory}/{saveDirectory}", "--file={workingDirectory}/NUL.txt", "{unknown}",
                     "{managementPort}", "{worldId", "{{worldId}}", "$env:LOCALAPPDATA", "${worldId}",
                     "%LOCALAPPDATA%", "$(command)", "--rcon-password=synthetic", "+rcon.password", "token=synthetic" })
            Reject((template with { Arguments = [argument] }).Validate, "an unportable argument or unsupported expansion was accepted");

        var rcon = template with { CommandTransport = "Rcon", StopCommand = "/quit",
            Arguments = ["--game-port={gamePort}", "--rcon-port={managementPort}"] };
        rcon.Validate();
        Reject(() => rcon.BindToWorkingDirectory(bound.WorkingDirectory), "RCON was bound without a local management port");
        Reject(() => rcon.BindToWorkingDirectory(bound.WorkingDirectory, 44002), "a management port matched another game port");
        Reject(() => bound.ValidateBinding(-1), "an invalid bound game port was accepted");
        Reject(() => bound.ExpandArguments(44001, save, "../world"), "untrusted world ID entered a path argument");
        var reservedChild = (template with { Arguments = ["{saveDirectory}/{worldId}1.save"] }).BindToWorkingDirectory(bound.WorkingDirectory);
        Reject(() => reservedChild.ExpandArguments(44001, save, "COM"), "expanded path reached a reserved Windows device name");
        var rconBound = rcon.BindToWorkingDirectory(bound.WorkingDirectory, 44003);
        Require(rconBound.ExpandArguments(44001, save, "World").SequenceEqual(["--game-port=44001", "--rcon-port=44003"]),
            "RCON management port was not bound as an integer argument");
        Reject(() => rconBound.ValidateBinding(44003), "the actual bound game port conflicted with management");
        var withDefault = (rcon with { DefaultManagementPort = 44004 }).BindToWorkingDirectory(bound.WorkingDirectory);
        Require(withDefault.EffectiveManagementPort == 44004, "a portable RCON default failed to bind");
        var plain = template with { PrimaryProtocol = "UDP", StatusProtocol = "MinecraftBedrock",
            CommandTransport = "None", StopCommand = null, LogSource = "None", Arguments = [] };
        plain.Validate();
        (template with { StopCommand = null }).Validate();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Reject(Action action, string message)
    {
        try { action(); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException(message);
    }
}
