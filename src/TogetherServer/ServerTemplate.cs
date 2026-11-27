using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace TogetherServer;

public sealed record CustomExecutableOptions(ServerTemplate Template, string WorkingDirectory, int? ManagementPort)
{
    [JsonIgnore]
    public int? EffectiveManagementPort => ManagementPort ?? Template?.DefaultManagementPort;

    public void ValidateBinding(int gamePort)
    {
        if (Template is null) throw new ArgumentException("Choose a server template.");
        Template.Validate();
        ValidateLocalDirectory(WorkingDirectory, "Choose a full path to the server's working directory.");
        if (Template.CommandTransport != "Rcon" && ManagementPort is not null)
            throw new ArgumentException("A management port requires RCON command transport.");
        if (Template.CommandTransport == "Rcon" && EffectiveManagementPort is null)
            throw new ArgumentException("Choose a local management port for RCON.");
        Template.ValidatePorts(gamePort, EffectiveManagementPort);
    }

    public string[] ExpandArguments(int gamePort, string saveDirectory, string worldId)
    {
        ValidateBinding(gamePort);
        ValidateLocalDirectory(saveDirectory, "Choose a full path to the server's save directory.");
        if (worldId is not { Length: > 0 and <= 64 } || !ServerTemplate.IsPortablePathSegment(worldId))
            throw new ArgumentException("Choose a valid world name of at most 64 characters.");

        var arguments = Template.Arguments.Select(argument => ServerTemplate.ExpandArgument(argument, placeholder => placeholder switch
        {
            "gamePort" => gamePort.ToString(CultureInfo.InvariantCulture),
            "managementPort" => EffectiveManagementPort!.Value.ToString(CultureInfo.InvariantCulture),
            "saveDirectory" => saveDirectory,
            "workingDirectory" => WorkingDirectory,
            "worldId" => worldId,
            _ => throw new ArgumentException("The template uses an unsupported argument placeholder.")
        })).ToArray();
        if (arguments.Sum(argument => argument.Length + 1) > 16_384)
            throw new ArgumentException("The expanded server arguments are too long.");
        return arguments;
    }

    private static void ValidateLocalDirectory(string? directory, string message)
    {
        if (!ServerTemplate.IsSingleLine(directory, 4_096) || !Path.IsPathFullyQualified(directory))
            throw new ArgumentException(message);
    }
}

// This portable definition never includes the installed executable, owner paths, or local credentials.
public sealed partial record ServerTemplate(
    int SchemaVersion,
    string Id,
    string Revision,
    string Name,
    string[] Arguments,
    int DefaultGamePort,
    string PrimaryProtocol,
    GamePort[] AdditionalPorts,
    string LogSource,
    string? LogFile,
    string CommandTransport,
    string? StopCommand,
    string StatusProtocol,
    int? DefaultManagementPort,
    string? SourceUrl = null,
    string? TestedVersion = null)
{
    public const int CurrentSchemaVersion = 1;
    public const int MaxFileBytes = 32 * 1024;
    private const int MaxArguments = 32;
    private const int MaxArgumentLength = 512;
    private const int MaxAdditionalPorts = 8;
    private const int MaxLogFileLength = 240;

    private static readonly JsonSerializerOptions PortableJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly byte[] Utf8Bom = [0xef, 0xbb, 0xbf];
    private static readonly string[] TemplateProperties =
    [
        "schemaVersion", "id", "revision", "name", "arguments", "defaultGamePort", "primaryProtocol",
        "additionalPorts", "logSource", "logFile", "commandTransport", "stopCommand", "statusProtocol",
        "defaultManagementPort", "sourceUrl", "testedVersion"
    ];
    private static readonly string[] PortProperties = ["protocol", "port", "label", "family"];

    public static async Task<ServerTemplate> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        var bytes = new byte[MaxFileBytes + 1];
        var received = 0;
        while (received < bytes.Length)
        {
            var count = await stream.ReadAsync(bytes.AsMemory(received), cancellationToken);
            if (count == 0) break;
            received += count;
        }
        cancellationToken.ThrowIfCancellationRequested();
        return Parse(bytes.AsSpan(0, received));
    }

    public static ServerTemplate Parse(ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length > MaxFileBytes)
            throw new ArgumentException("A server template cannot exceed 32 KiB.");
        if (utf8.StartsWith(Utf8Bom)) utf8 = utf8[Utf8Bom.Length..];

        try
        {
            // Verify the whole input before reading string values from the JSON document.
            StrictUtf8.GetCharCount(utf8);
            using var document = JsonDocument.Parse(utf8.ToArray(), new JsonDocumentOptions { MaxDepth = 6 });
            var root = document.RootElement;
            RejectUnknownOrDuplicateProperties(root, TemplateProperties);
            var arguments = RequiredArray(root, "arguments", MaxArguments)
                .EnumerateArray().Select(ReadString).ToArray();
            var additionalPorts = RequiredArray(root, "additionalPorts", MaxAdditionalPorts)
                .EnumerateArray().Select(ReadPort).ToArray();
            var template = new ServerTemplate(
                RequiredInt(root, "schemaVersion"), RequiredString(root, "id"), RequiredString(root, "revision"),
                RequiredString(root, "name"), arguments, RequiredInt(root, "defaultGamePort"),
                RequiredString(root, "primaryProtocol"), additionalPorts,
                RequiredString(root, "logSource"), OptionalString(root, "logFile"),
                RequiredString(root, "commandTransport"), OptionalString(root, "stopCommand"),
                RequiredString(root, "statusProtocol"), OptionalInt(root, "defaultManagementPort"),
                OptionalString(root, "sourceUrl"), OptionalString(root, "testedVersion"));
            template.Validate();
            return template;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or DecoderFallbackException)
        {
            throw new ArgumentException("The server template must be a valid UTF-8 JSON object.");
        }
    }

    public CustomExecutableOptions BindToWorkingDirectory(string workingDirectory, int? managementPort = null)
    {
        var options = new CustomExecutableOptions(this, workingDirectory, managementPort);
        options.ValidateBinding(DefaultGamePort);
        return options;
    }

    public byte[] ToPortableJson()
    {
        ValidateDefinition();
        return EncodePortableJson();
    }

    public void Validate()
    {
        ValidateDefinition();
        EncodePortableJson();
    }

    private byte[] EncodePortableJson()
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(this, PortableJson);
        if (bytes.Length > MaxFileBytes)
            throw new ArgumentException("A server template cannot exceed 32 KiB when exported.");
        return bytes;
    }

    private void ValidateDefinition()
    {
        if (SchemaVersion != CurrentSchemaVersion)
            throw new ArgumentException("This server template schema version is unsupported.");
        if (Id is not { Length: > 0 and <= 64 } || !TemplateIdPattern().IsMatch(Id) ||
            Id.Contains("..", StringComparison.Ordinal) || !IsPortablePathSegment(Id))
            throw new ArgumentException("Template ID must be 1 to 64 lowercase letters, digits, hyphens, underscores, or dots.");
        if (!IsSingleLine(Revision, 40) || !IsSingleLine(Name, 80) ||
            TestedVersion is not null && !IsSingleLine(TestedVersion, 100))
            throw new ArgumentException("Use a short, single-line template name, revision, and tested version.");
        if (SourceUrl is { } source && !IsSourceUrl(source))
            throw new ArgumentException("The template source must be an HTTPS link without credentials, a query, or a fragment.");

        if (PrimaryProtocol is not ("TCP" or "UDP"))
            throw new ArgumentException("Choose TCP or UDP for the primary game port.");
        if (StatusProtocol is not ("None" or "TcpListener" or "A2S" or "MinecraftJava" or "MinecraftBedrock"))
            throw new ArgumentException("Choose a supported status protocol.");
        if ((StatusProtocol is "TcpListener" or "MinecraftJava") && PrimaryProtocol != "TCP" ||
            (StatusProtocol is "A2S" or "MinecraftBedrock") && PrimaryProtocol != "UDP")
            throw new ArgumentException("The selected status protocol must match the primary game's TCP or UDP port.");

        if (LogSource is not ("Console" or "File" or "None"))
            throw new ArgumentException("Choose Console, File, or None as the log source.");
        if (LogSource == "File" ? !IsPortableRelativePath(LogFile) : LogFile is not null)
            throw new ArgumentException("File logs require a relative path with forward slashes. Other log sources cannot set a log file.");

        if (CommandTransport is not ("Stdin" or "WindowsConsole" or "Rcon" or "None"))
            throw new ArgumentException("Choose Stdin, WindowsConsole, Rcon, or None as the command transport.");
        if (StopCommand is not null && CommandTransport == "None")
            throw new ArgumentException("Choose a command transport to configure a graceful Stop command.");
        if (StopCommand is not null && !IsFixedStopCommand(StopCommand))
            throw new ArgumentException("A graceful Stop command must be one fixed line of at most 128 characters.");
        if (CommandTransport != "Rcon" && DefaultManagementPort is not null)
            throw new ArgumentException("A management port requires RCON command transport.");
        ValidatePorts(DefaultGamePort, DefaultManagementPort);

        if (Arguments is not { Length: <= MaxArguments })
            throw new ArgumentException("A server template may contain at most 32 arguments.");
        foreach (var argument in Arguments) ValidateArgument(argument);
    }

    internal void ValidatePorts(int gamePort, int? managementPort)
    {
        if (!ValidPort(gamePort) || managementPort is { } management && !ValidPort(management))
            throw new ArgumentException("Game and management ports must be from 1024 to 65535.");
        if (AdditionalPorts is not { Length: <= MaxAdditionalPorts })
            throw new ArgumentException("A server template may declare at most eight additional ports.");

        var ports = new List<GamePort> { new(PrimaryProtocol, gamePort, "Game") };
        foreach (var port in AdditionalPorts)
        {
            if (port is null || port.Protocol is not ("TCP" or "UDP") || !ValidPort(port.Port) ||
                port.Family is not ("Any" or "IPv4" or "IPv6") || !IsSingleLine(port.Label, 64))
                throw new ArgumentException("Every additional port needs a TCP or UDP port, label, and valid address family.");
            if (ports.Any(other => other.Port == port.Port && other.Protocol == port.Protocol &&
                (other.Family == "Any" || port.Family == "Any" || other.Family == port.Family)))
                throw new ArgumentException("The server template declares overlapping game ports.");
            ports.Add(port);
        }
        if (managementPort is { } rcon && ports.Any(port => port.Port == rcon))
            throw new ArgumentException("The management port must differ from every declared game port.");
    }

    private void ValidateArgument(string? argument)
    {
        if (!IsSingleLine(argument, MaxArgumentLength, allowEmpty: true))
            throw new ArgumentException("Every server argument must be at most 512 characters on one line.");
        if (argument.Contains('\\') || NonPortableArgumentPath().IsMatch(argument))
            throw new ArgumentException("Server arguments must use portable relative paths or a directory placeholder.");
        if (HasShellSyntax(argument) || SecretArgument().IsMatch(argument))
            throw new ArgumentException("Server arguments cannot include shell syntax or credential switches.");

        _ = ExpandArgument(argument, placeholder => placeholder switch
        {
            "gamePort" or "worldId" or "saveDirectory" or "workingDirectory" => "value",
            "managementPort" when CommandTransport == "Rcon" => "value",
            "managementPort" => throw new ArgumentException("The management port placeholder requires RCON command transport."),
            _ => throw new ArgumentException("The template uses an unsupported argument placeholder.")
        });
    }

    private static void ValidateDirectoryPrefix(string prefix)
    {
        if (prefix.Length > 0 && (prefix[0] is not ('-' or '+') || !prefix.EndsWith('=') ||
            prefix[..^1].Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '+' or '.' or '_'))))
            throw new ArgumentException("A directory placeholder must begin its argument value.");
    }

    internal static string ExpandArgument(string argument, Func<string, string> resolve)
    {
        var consumed = 0;
        var endOfDirectory = -1;
        var result = new StringBuilder(argument.Length);
        foreach (Match match in ArgumentPlaceholder().Matches(argument))
        {
            AppendLiteral(argument.AsSpan(consumed, match.Index - consumed));
            var placeholder = match.Groups[1].Value;
            result.Append(resolve(placeholder));
            if (placeholder is "saveDirectory" or "workingDirectory")
            {
                if (endOfDirectory >= 0) throw new ArgumentException("A server argument may contain only one directory placeholder.");
                ValidateDirectoryPrefix(argument[..match.Index]);
                endOfDirectory = result.Length;
            }
            consumed = match.Index + match.Length;
        }
        AppendLiteral(argument.AsSpan(consumed));
        var expanded = result.ToString();
        if (endOfDirectory >= 0 && expanded.Length > endOfDirectory &&
            (expanded[endOfDirectory] != '/' || !IsPortableRelativePath(expanded[(endOfDirectory + 1)..])))
            throw new ArgumentException("A directory placeholder may be followed only by a relative child path.");
        return expanded;

        void AppendLiteral(ReadOnlySpan<char> literal)
        {
            if (literal.IndexOfAny('{', '}') >= 0)
                throw new ArgumentException("The template has an invalid argument placeholder.");
            result.Append(literal);
        }
    }

    internal static bool IsSingleLine([NotNullWhen(true)] string? value, int maxLength, bool allowEmpty = false)
    {
        if (value is null || value.Length > maxLength || !allowEmpty && string.IsNullOrWhiteSpace(value)) return false;
        try { StrictUtf8.GetByteCount(value); }
        catch (EncoderFallbackException) { return false; }
        foreach (var rune in value.EnumerateRunes())
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) return false;
        return true;
    }

    private static bool IsPortableRelativePath(string? path) =>
        IsSingleLine(path, MaxLogFileLength) && path.Split('/').All(IsPortablePathSegment);

    internal static bool IsPortablePathSegment(string segment)
    {
        if (!IsSingleLine(segment, 240) || segment != segment.Trim() || segment.EndsWith('.') ||
            segment.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0) return false;
        var stem = segment.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") return false;
        return stem.Length != 4 || !(stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) ||
            stem[3] is not (>= '0' and <= '9' or '¹' or '²' or '³');
    }

    private static bool IsFixedStopCommand(string stopCommand) =>
        IsSingleLine(stopCommand, 128) && stopCommand == stopCommand.Trim() &&
        stopCommand.IndexOfAny(['{', '}', ';']) < 0 && !HasShellSyntax(stopCommand);

    private static bool IsSourceUrl(string source) => IsSingleLine(source, 512) &&
        source.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !source.Any(char.IsWhiteSpace) &&
        source.IndexOfAny(['\\', '?', '#']) < 0 && Uri.TryCreate(source, UriKind.Absolute, out var uri) &&
        uri.IsWellFormedOriginalString() && uri.UserInfo.Length == 0 && uri.HostNameType == UriHostNameType.Dns && !uri.IsLoopback;

    private static bool ValidPort(int port) => port is >= 1024 and <= 65535;

    private static bool HasShellSyntax(string value) => ShellSyntax().IsMatch(value);

    private static void RejectUnknownOrDuplicateProperties(JsonElement element, string[] allowed)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Expected a template object or additional port object.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            if (!allowed.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name))
                throw new ArgumentException("The server template contains an unknown or duplicate property.");
    }

    private static GamePort ReadPort(JsonElement element)
    {
        RejectUnknownOrDuplicateProperties(element, PortProperties);
        return new(RequiredString(element, "protocol"), RequiredInt(element, "port"), RequiredString(element, "label"),
            element.TryGetProperty("family", out var family) ? ReadString(family) : "Any");
    }

    private static JsonElement Required(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value : throw new ArgumentException($"The template requires {name}.");

    private static string RequiredString(JsonElement element, string name) => ReadString(Required(element, name));

    private static string ReadString(JsonElement value) => value.ValueKind == JsonValueKind.String
        ? value.GetString()! : throw new ArgumentException("Expected a string in the server template.");

    private static string? OptionalString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? ReadString(value) : null;

    private static int RequiredInt(JsonElement element, string name) => ReadInt(Required(element, name));

    private static int ReadInt(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
        ? number : throw new ArgumentException("Expected a whole number in the server template.");

    private static int? OptionalInt(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? ReadInt(value) : null;

    private static JsonElement RequiredArray(JsonElement element, string name, int maximum)
    {
        var array = Required(element, name);
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > maximum)
            throw new ArgumentException($"The template needs a {name} array with at most {maximum} entries.");
        return array;
    }

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9._-]*[a-z0-9])?$")]
    private static partial Regex TemplateIdPattern();

    [GeneratedRegex(@"\{([A-Za-z]+)\}")]
    private static partial Regex ArgumentPlaceholder();

    [GeneratedRegex("""(^|[\s=@,:;"'(\[])(/|[A-Za-z]:)|(^|[/\s=@,:;"'(\[])\.{2,}(?=$|[/\s=,:;"')\]])""")]
    private static partial Regex NonPortableArgumentPath();

    [GeneratedRegex("""(?:^|[\s"'])(?:[-+]{1,2}[a-z0-9_.-]*(?:password|passwd|passphrase|secret|token|api[-_.]?key|rcon[-_.]?(?:pass|pw))[a-z0-9_.-]*(?=$|[=:\s"'])|(?:password|passwd|passphrase|secret|token|api[-_.]?key|rcon[-_.]?(?:pass|pw))\s*[:=])""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretArgument();

    [GeneratedRegex("""\$[({]|\$env:|%(?:[a-z_][a-z0-9_.() -]*%|[0-9*])|![a-z_][a-z0-9_.() -]*!|[|<>`]|&&""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShellSyntax();
}
