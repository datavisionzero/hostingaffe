using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Hostingaffe.Application.Acts;
using Hostingaffe.Domain;
using Hostingaffe.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Hostingaffe.Api.Http;

/// <summary>Write the ha export tree and its importable JSON, reading each file once.</summary>
public sealed class RecordArchive(IServiceProvider services, HostingaffeDbContext database, IOptions<JsonOptions> options)
{
    private T Act<T>() where T : notnull => services.GetRequiredService<T>();
    private JsonSerializerOptions Json => options.Value.SerializerOptions;

    public async Task<Stream> CreateAsync(CancellationToken ct)
    {
        // Assemble privately before sending headers. A cancelled read or a concurrent
        // deletion must not turn a partial archive into a successful download.
        var archive = TemporaryFile();
        try
        {
            await using var document = TemporaryFile();
            // All relationships and file revisions in this download belong to one instant.
            await using var snapshot = await database.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
            database.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
            using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true))
            {
                using (var json = new Utf8JsonWriter(document, new() { Indented = true }))
                {
                    json.WriteStartObject();
                    json.WriteStartArray("providers");
                    foreach (var item in await Act<ListProviders>().ExecuteAsync(ct))
                    {
                        var provider = await Act<ReadProvider>().ExecuteAsync(item.Key, ct);
                        var history = await Act<ReadProviderHistory>().ExecuteAsync(item.Key, ct);
                        Object(json, provider);
                        Field(json, "history", history);
                        json.WriteEndObject();
                        await json.FlushAsync(ct);
                        Text(zip, $"providers/{item.Key}.md", Details(provider.Name, provider.Description, provider) + History(history));
                    }
                    json.WriteEndArray();
                    json.WriteStartArray("machines");
                    var installed = (await Act<ListInstallations>().ExecuteAsync(null, null, null, null, null, null, null, null, true, ct))
                        .ToLookup(i => i.Machine);
                    foreach (var item in await Act<ListMachines>().ExecuteAsync(null, null, true, null, ct))
                    {
                        string dir = $"machines/{item.Key}";
                        var machine = await Act<ReadMachine>().ExecuteAsync(item.Key, ct);
                        var history = await Act<ReadMachineHistory>().ExecuteAsync(item.Key, ct);
                        Object(json, machine);
                        Field(json, "history", history);
                        Text(zip, $"{dir}/README.md", Details(machine.Name, machine.Description, machine));
                        Text(zip, $"{dir}/history.md", History(history));
                        await FilesAsync(zip, json, dir, AnchorKind.Machine, item.Key, ct);
                        json.WriteStartArray("installations");
                        foreach (var installation in installed[item.Key])
                            await InstallationAsync(zip, json, $"{dir}/installations/{installation.Key}", installation.Key, ct);
                        json.WriteEndArray();
                        json.WriteEndObject();
                    }
                    json.WriteEndArray();
                    json.WriteStartArray("software");
                    foreach (var item in await Act<ListSoftware>().ExecuteAsync(ct))
                    {
                        var software = await Act<ReadSoftware>().ExecuteAsync(item.Key, ct);
                        var history = await Act<ReadSoftwareHistory>().ExecuteAsync(item.Key, ct);
                        Object(json, software);
                        Field(json, "history", history);
                        json.WriteEndObject();
                        Text(zip, $"software/{item.Key}.md", Details(software.Name, software.Description, software) + History(history));
                        await json.FlushAsync(ct);
                    }
                    json.WriteEndArray();
                    json.WriteStartArray("pages");
                    foreach (var item in await Act<ListPages>().ExecuteAsync(null, null, null, null, ct))
                    {
                        var page = await Act<ReadPage>().ExecuteAsync(item.Slug, ct);
                        var history = await Act<ReadPageHistory>().ExecuteAsync(item.Slug, ct);
                        Object(json, page);
                        Field(json, "history", history);
                        json.WriteEndObject();
                        Text(zip, $"pages/{item.Slug}.md", $"# {page.Title}\n\n{page.Body}\n\n" + History(history));
                        await json.FlushAsync(ct);
                    }
                    json.WriteEndArray();
                    json.WriteEndObject();
                }
                await snapshot.CommitAsync(ct);
                document.Position = 0;
                using (var target = Entry(zip, "export.json"))
                    await document.CopyToAsync(target, ct);
                Text(zip, "README.md", "# The hostingaffe record\n\n[Importable record](export.json)\n\nMachines and installations are under `machines/`. Providers, software and pages have their own directories. Each owner's files are under `files/`.\n");
            }
            archive.Position = 0;
            return archive;
        }
        catch
        {
            await archive.DisposeAsync();
            throw;
        }
    }

    private async Task InstallationAsync(ZipArchive zip, Utf8JsonWriter json, string dir, string key, CancellationToken ct)
    {
        var installation = await Act<ReadInstallation>().ExecuteAsync(key, ct);
        var history = await Act<ReadInstallationHistory>().ExecuteAsync(key, ct);
        Object(json, installation);
        Field(json, "history", history);
        Text(zip, $"{dir}/README.md", Details(installation.Name, installation.Description, installation));
        Text(zip, $"{dir}/history.md", History(history));
        json.WriteStartArray("deployments");
        var summaries = await Act<ListDeployments>().ExecuteAsync(key, ct);
        var sections = new Dictionary<int, string>();
        foreach (var summary in summaries.OrderBy(d => d.Number))
        {
            var deployment = await Act<ReadDeployment>().ExecuteAsync(key, summary.Number, ct);
            JsonSerializer.Serialize(json, deployment, Json);
            sections[summary.Number] = Details($"Deployment {summary.Number}", deployment.Note, deployment);
        }
        json.WriteEndArray();
        // JSON preserves deployment numbering for import. Readers see the latest by "at" first.
        Text(zip, $"{dir}/deployments.md", $"# Deployments of {key}\n\n" + string.Concat(summaries.Select(d => sections[d.Number])));
        await FilesAsync(zip, json, dir, AnchorKind.Installation, key, ct);
        json.WriteEndObject();
    }

    private async Task FilesAsync(ZipArchive zip, Utf8JsonWriter json, string dir, AnchorKind kind, string key, CancellationToken ct)
    {
        json.WriteStartArray("files");
        foreach (var item in await Act<ListFiles>().ExecuteAsync(kind, key, ct))
        {
            var file = await Act<ReadFile>().ExecuteAsync(kind, key, item.Path, null, ct);
            JsonSerializer.Serialize(json, file, Json);
            // Bound the JSON writer's buffer even when one owner has many large files.
            await json.FlushAsync(ct);
            Text(zip, $"{dir}/files/{Hostingaffe.Domain.Files.FilePath.Normalize(file.Path)}", file.Content);
        }
        json.WriteEndArray();
    }

    private void Object<T>(Utf8JsonWriter json, T record)
    {
        json.WriteStartObject();
        foreach (var field in JsonSerializer.SerializeToElement(record, Json).EnumerateObject()) field.WriteTo(json);
    }

    private void Field<T>(Utf8JsonWriter json, string name, T value)
    {
        json.WritePropertyName(name);
        JsonSerializer.Serialize(json, value, Json);
    }

    private string Details<T>(string title, string body, T record)
    {
        var text = new StringBuilder($"# {title}\n\n{body}\n\n");
        foreach (var field in JsonSerializer.SerializeToElement(record, Json).EnumerateObject())
        {
            if (field.Name is "description" or "note" || field.Value.ValueKind == JsonValueKind.Null) continue;
            text.Append("- ").Append(field.Name).Append(": ").Append(field.Value.ToString()).Append('\n');
        }
        return text.Append('\n').ToString();
    }

    private static string History(IEnumerable<HistoryEntryShape> entries)
    {
        var text = new StringBuilder("## History\n\n");
        foreach (var entry in entries)
            text.Append($"{entry.At:O} · {entry.Actor.Name} · {entry.Field}: {entry.OldValue} → {entry.NewValue} {entry.Note}\n\n");
        return text.ToString();
    }

    private static Stream Entry(ZipArchive zip, string name)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Fastest);
        entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
        return entry.Open();
    }

    private static void Text(ZipArchive zip, string path, string content)
    {
        using var entry = Entry(zip, path);
        using var writer = new StreamWriter(entry, new UTF8Encoding(false));
        writer.Write(content);
    }

    private static FileStream TemporaryFile()
    {
        var settings = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None,
            Options = FileOptions.DeleteOnClose | FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows()) settings.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), settings);
    }
}
