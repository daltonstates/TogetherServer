using System.Text;
using System.Text.Json;

namespace TogetherServer;

internal static class CustomTemplateLocalRoutes
{
    private const string TemplateFilter = "Server templates (*.json)|*.json";

    public static void Map(WebApplication app, DesktopWindow? desktop, HostManager manager,
        SemaphoreSlim modeGate, Func<bool> isFriend, Func<bool> isBusy, bool staging)
    {
        IResult? Denial()
        {
            if (staging) return Reply(false, "StagingCustomDisabled", "Custom profiles are unavailable in the isolated development instance.");
            if (isFriend()) return Reply(false, "FriendMode", "Switch to Host mode first.");
            if (isBusy()) return Reply(false, "HostUnavailable", "TogetherServer is closing or applying an update.");
            return null;
        }

        app.MapPost("/api/local/server-templates/import", async (HttpContext context) =>
        {
            if (Denial() is { } denied) return denied;
            if (desktop is null) return WindowUnavailable();
            try
            {
                var file = await desktop.PickFileAsync("Import a server template", TemplateFilter);
                if (file is null) return Reply(false, "Canceled", "Choose a template file to import.");
                if (Denial() is { } afterPicker) return afterPicker;
                var template = await ReadFileAsync(file, context.RequestAborted);
                if (Denial() is { } afterRead) return afterRead;
                return Results.Json(new { ok = true, code = "TemplateImported", message = "Template loaded for review.", template });
            }
            catch (ArgumentException ex) { return Reply(false, "InvalidServerTemplate", ex.Message); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
            { return Reply(false, "TemplateImportFailed", "The selected template file could not be read."); }
        });
        app.MapPost("/api/local/server-templates/export", async (HttpContext context) =>
        {
            if (Denial() is { } denied) return denied;
            if (desktop is null) return WindowUnavailable();
            try
            {
                var payload = await ReadObjectAsync(context, ServerTemplate.MaxFileBytes + 128, "template");
                var template = ServerTemplate.Parse(Encoding.UTF8.GetBytes(payload.GetProperty("template").GetRawText()));
                var bytes = template.ToPortableJson();
                var file = await desktop.PickSaveFileAsync("Export a server template", TemplateFilter, $"{template.Id}.server-template.json");
                if (file is null) return Reply(false, "Canceled", "Choose a destination for the template.");
                await modeGate.WaitAsync(context.RequestAborted);
                try
                {
                    if (Denial() is { } afterPicker) return afterPicker;
                    await WriteNewFileAsync(file, bytes, context.RequestAborted);
                    return Reply(true, "TemplateExported", "Server template exported.");
                }
                finally { modeGate.Release(); }
            }
            catch (ArgumentException ex) { return Reply(false, "InvalidServerTemplate", ex.Message); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
            { return Reply(false, "TemplateExportFailed", "Choose a new JSON file in a writable folder."); }
        });
        app.MapPost("/api/local/server-templates/browse-executable", async () =>
        {
            if (Denial() is { } denied) return denied;
            if (desktop is null) return WindowUnavailable();
            try
            {
                var path = await desktop.PickFileAsync("Choose an installed game server", "Applications (*.exe)|*.exe");
                if (Denial() is { } afterPicker) return afterPicker;
                if (path is null) return Reply(false, "Canceled", "Choose the installed dedicated server executable.");
                return Results.Json(new { ok = true, code = "PathSelected", message = "Server executable selected.", path });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
            { return Reply(false, "BrowseFailed", "The executable picker could not open."); }
        });
        app.MapPut("/api/local/profiles/{id:guid}/template-rcon-password", async (HttpContext context, Guid id) =>
        {
            if (Denial() is { } denied) return denied;
            string? password;
            try { password = (await ReadObjectAsync(context, 1024, "password")).GetProperty("password").GetString(); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            { return Reply(false, "InvalidTemplateRconPassword", "Send one bounded password field."); }
            await modeGate.WaitAsync(context.RequestAborted);
            try
            {
                if (Denial() is { } beforeSave) return beforeSave;
                return Results.Json(await manager.SetTemplateRconPasswordAsync(id, password));
            }
            finally { modeGate.Release(); }
        });
        app.MapPost("/api/local/profiles/{id:guid}/console", async (HttpContext context, Guid id) =>
        {
            if (Denial() is { } denied) return denied;
            CustomConsoleRequest request;
            try
            {
                var payload = await ReadObjectAsync(context, 7 * 1024, "operationId", "command");
                request = new(payload.GetProperty("operationId").GetGuid(), payload.GetProperty("command").GetString() ?? "");
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException)
            { return Reply(false, "InvalidConsoleCommand", "Send one game command and the exact current run ID."); }
            await modeGate.WaitAsync(context.RequestAborted);
            try
            {
                if (Denial() is { } beforeDispatch) return beforeDispatch;
                return Results.Json(await manager.SendCustomConsoleCommandAsync(id, request, context.RequestAborted));
            }
            finally { modeGate.Release(); }
        });
    }

    internal static async Task<int> ValidateFromCommandLineAsync(string[] args)
    {
        if (args.Length != 2)
        {
            DiagnosticOutput.WriteError("Usage: TogetherServer --validate-server-template <file>");
            return 2;
        }
        try
        {
            await ReadFileAsync(args[1], CancellationToken.None);
            DiagnosticOutput.WriteLine("Valid TogetherServer server template.");
            return 0;
        }
        catch (ArgumentException ex) { DiagnosticOutput.WriteError(ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        { DiagnosticOutput.WriteError("The specified server template could not be read."); }
        return 1;
    }

    private static async Task<ServerTemplate> ReadFileAsync(string file, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        return await ServerTemplate.ReadAsync(stream, cancellationToken);
    }

    private static async Task<JsonElement> ReadObjectAsync(HttpContext context, int bound, params string[] fields)
    {
        if (!context.Request.HasJsonContentType() || context.Request.QueryString.HasValue)
            throw new ArgumentException("Send only the supported JSON fields.");
        var payload = await SharedWorldReceiptTrust.ReadBoundedAsync(context.Request.Body, context.Request.ContentLength,
            bound, context.RequestAborted);
        if (payload is null) throw new ArgumentException("The request is empty or too large.");
        try
        {
            using var json = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 8 });
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal)
                    .SequenceEqual(fields.Order(StringComparer.Ordinal)))
                throw new ArgumentException("Send only the supported JSON fields.");
            return json.RootElement.Clone();
        }
        catch (JsonException) { throw new ArgumentException("The request must be valid JSON."); }
    }

    private static async Task WriteNewFileAsync(string file, byte[] bytes, CancellationToken cancellationToken)
    {
        if (!Path.GetExtension(file).Equals(".json", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a .json filename for the template.");
        var directory = Path.GetDirectoryName(Path.GetFullPath(file))!;
        var temporary = Path.Combine(directory, ".together-server-template-" + Guid.NewGuid().ToString("N") + ".tmp");
        var created = false;
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                await output.WriteAsync(bytes, cancellationToken);
                await output.FlushAsync(cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, file);
        }
        finally
        {
            try { if (created) File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static IResult WindowUnavailable() =>
        Reply(false, "WindowUnavailable", "Open the TogetherServer window to choose files.");

    private static IResult Reply(bool ok, string code, string message) =>
        Results.Json(new { ok, code, message });
}
