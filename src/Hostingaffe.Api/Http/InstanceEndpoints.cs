using Hostingaffe.Api.Hosting;
using Hostingaffe.Application.Acts;
using Hostingaffe.Application.Ports;

namespace Hostingaffe.Api.Http;

/// <summary>What <c>GET /api/version</c> answers.</summary>
public sealed record VersionResponse(string Version);
public sealed record ExportDownload(string Url);

/// <summary>
/// The instance and the caller (<c>docs/api.md</c>, Endpoints): the one
/// endpoint outside the door, and the first one a client calls inside it.
/// </summary>
public static class InstanceEndpoints
{
    public static IEndpointRouteBuilder MapInstance(this IEndpointRouteBuilder endpoints)
    {
        // No authentication, by design: the CLI asks this before it knows
        // whether its token is any good, to report skew as skew and not as a
        // refusal.
        endpoints.MapGet("/version", () => new VersionResponse(InstanceVersion.Value))
            .AllowAnonymous()
            .WithName("ReadVersion")
            .WithSummary("The version of this instance.");

        endpoints.MapGet("/me", (ReadMe readMe, CancellationToken cancellationToken) =>
                readMe.ExecuteAsync(cancellationToken))
            .RequireAuthorization()
            .WithName("ReadMe")
            .WithSummary("The caller: identity, role, owner and the token it came in under.")
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        const string archivePath = "/export/archive";
        endpoints.MapGet("/export", (SmtpSettings settings) =>
                new ExportDownload(settings.PublicUrl is { } origin
                    ? new Uri(origin, Routes.Api + archivePath).AbsoluteUri : Routes.Api + archivePath))
            .RequireAuthorization()
            .WithName("ExportRecord")
            .WithSummary("Get the download URL of the complete record as a ZIP with export.json, Markdown and files. Open it in a browser signed in to the instance.");

        endpoints.MapGet(archivePath, async (RecordArchive export, HttpResponse response, CancellationToken ct) =>
            {
                response.Headers.CacheControl = "private, no-store";
                return Results.File(await export.CreateAsync(ct), "application/zip", "hostingaffe.zip");
            })
            .RequireAuthorization()
            .WithName("DownloadRecordArchive")
            .WithSummary("Download the export tree as a ZIP with the caller's current instance access.")
            .Produces<Stream>(StatusCodes.Status200OK, contentType: "application/zip")
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        return endpoints;
    }
}
