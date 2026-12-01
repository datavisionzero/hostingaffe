using Hostingaffe.Application.Acts;

namespace Hostingaffe.Api.Http;

/// <summary>
/// Machines (<c>docs/api.md</c>): the computers the instance is a record of,
/// reached by the key an operator chose for them (<c>CONTEXT.md</c>, Key).
/// </summary>
/// <remarks>
/// Retiring and deleting are two different ends. <c>status=retired</c> is the
/// normal one and keeps everything, and the machine only leaves the default
/// list; <c>DELETE</c> is for mistakes, takes the installations, files and
/// deployments with it, and is undone for the grace period (ADR 0013).
/// </remarks>
public static class MachineEndpoints
{
    public static IEndpointRouteBuilder MapMachines(this IEndpointRouteBuilder endpoints)
    {
        var door = endpoints.MapGroup("/machines")
            .RequireAuthorization()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        door.MapGet(
                string.Empty,
                (string? status, string? kind, bool? retired, string? activity, string? provider,
                 ListMachines list, CancellationToken cancellationToken) =>
                    list.ExecuteAsync(status, kind, retired ?? false, activity, provider, cancellationToken))
            .WithName("ListMachines")
            .WithSummary(
                "Every machine as a slim MachineSummary, by key, without the descriptions. `status`, `kind` and effective `provider` filter. "
                + "Retired machines are left out unless `retired=true` or `status=retired`; not paginated. "
                + "`activity` — a count of hours or days, `24h` or `7d`, at most `90d` — adds what has been going on "
                + "per row: how many acts and how many deployments fall inside the window, the newest deployment "
                + "whenever it was, how many installations are active, and how many drift findings the latest report "
                + "makes. Without it, none of that is read and the answer is what it always was.");

        door.MapPost(string.Empty, async (CreateMachineRequest? request, string? note, CreateMachine create, CancellationToken cancellationToken) =>
            {
                var machine = await create.ExecuteAsync(
                    request ?? new CreateMachineRequest(
                        null, null, null, null, null, null, null, null, null, null,
                        null, null, null, null, null, null, null, null, null, null, null),
                    note,
                    cancellationToken);

                return Results.Created($"{Routes.Api}/machines/{machine.Key}", machine);
            })
            .WithName("CreateMachine")
            .WithSummary("Create a machine: the key and the kind are required, everything else may arrive later. `host` is a vm's only. `note` goes into the history beside the change (ADR 0004).")
            .Produces<MachineShape>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest);

        door.MapGet("/{key}", (string key, ReadMachine read, CancellationToken cancellationToken) =>
                read.ExecuteAsync(key, cancellationToken))
            .WithName("ReadMachine")
            .WithSummary("The complete machine: every field, the host it runs on, and who touched it last.");

        door.MapGet("/{key}/installation-map", (string key, ReadInstallationMap read, CancellationToken cancellationToken) =>
                read.ExecuteAsync(key, cancellationToken))
            .WithName("ReadInstallationMap")
            .WithSummary("Every live installation on the machine, including retired ones, with role, status, URLs and latest deployment time in one read for the read-only installation map.")
            .Produces<InstallationMapShape>();

        door.MapGet("/{key}/context", (string key, ReadMachineContext read, CancellationToken cancellationToken) =>
                read.ExecuteAsync(key, cancellationToken))
            .WithName("ReadMachineContext")
            .WithSummary("Everything recorded about the machine as one Markdown document, in the order that brings first what is needed first: the machine, its installations with their version, ports and file list, the last deployments, the software, the pages that hang on any of it, and the instance's `decision` pages. File contents are not in it — they are one read of a file away, and they are what would fill a context window.")
            .Produces<MachineContextShape>();

        door.MapGet("/{key}/history", (string key, ReadMachineHistory read, CancellationToken cancellationToken) =>
                read.ExecuteAsync(key, cancellationToken))
            .WithName("ReadMachineHistory")
            .WithSummary("Every change to the machine, oldest first: who, when, which field, from what to what. The description records that it changed, not how.");

        door.MapPatch("/{key}", (string key, ChangeMachineRequest? request, string? note, HttpRequest http, ChangeMachine change, CancellationToken cancellationToken) =>
                change.ExecuteAsync(
                    key,
                    request ?? new ChangeMachineRequest(
                        null, null, null, null, null, null, null, null, null,
                        null, null, null, null, null, null, null, null, null, null, null),
                    http.Headers.IfMatch.ToString(),
                    note,
                    cancellationToken))
            .WithName("ChangeMachine")
            .WithSummary("Change any field but the key, which is immutable. A field left out stays as it is; the empty string clears a text field. `If-Match` with the `updated_at` last read guards the write. `note` goes into the history beside the change (ADR 0004).")
            .Produces<MachineShape>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed);

        door.MapDelete("/{key}", async (string key, string? note, MoveMachine move, CancellationToken cancellationToken) =>
            {
                await move.DeleteAsync(key, note, cancellationToken);
                return Results.NoContent();
            })
            .WithName("DeleteMachine")
            .WithSummary("Soft-delete a machine and everything on it — its installations, their files and deployments, and the vms it hosts. Its pages stay, still naming it. One carrying installations that installations on other machines depend on is refused as `transition`, with `dependents` saying how many. Deleting is for mistakes; retiring is `status=retired`. `note` goes into the history beside the change (ADR 0004).")
            .Produces(StatusCodes.Status204NoContent);

        door.MapPost("/{key}/restore", (string key, string? note, MoveMachine move, CancellationToken cancellationToken) =>
                move.RestoreAsync(key, note, cancellationToken))
            .WithName("RestoreMachine")
            .WithSummary("Bring a deleted machine back, with exactly what its deletion took — not with what was deleted on its own before that. `note` goes into the history beside the change (ADR 0004).")
            .Produces<MachineShape>()
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        // The key a machine holds so that it can report, and the three things a
        // person does with it. Reading says whether there is one and what became
        // of the last; issuing and revoking are a user's, never an agent's
        // (ADR 0016).
        door.MapGet("/{key}/token", (string key, ReadMachineToken read, CancellationToken cancellationToken) =>
                read.ExecuteAsync(key, cancellationToken))
            .WithName("ReadMachineToken")
            .WithSummary("Whether this machine has a token, its prefix, who issued it and when it was last used — and, where it has none, what became of the last one it had. No secret is in it, ever: only the hash is kept. An agent may read this.")
            .Produces<MachineTokenShape>();

        door.MapPost(
                "/{key}/token",
                async (string key, bool? rotate, string? note, IssueMachineToken issue, CancellationToken cancellationToken) =>
                {
                    var issued = await issue.ExecuteAsync(key, rotate ?? false, note, cancellationToken);
                    return Results.Created($"{Routes.Api}/machines/{key}/token", issued);
                })
            .WithName("IssueMachineToken")
            .WithMetadata(new OneTimeCredential())
            .ProducesProblem(StatusCodes.Status410Gone)
            .WithSummary("Issue the machine's token. **The secret is in this answer and nowhere afterwards.** A machine that already has one is `transition` unless `rotate=true` says so, and rotating revokes the old one in the same move — the cron on the host then fails visibly at its next run instead of quietly carrying on. A user's act: an agent administers no keys.")
            .Produces<IssuedMachineToken>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        door.MapDelete(
                "/{key}/token",
                async (string key, string? note, RevokeMachineToken revoke, CancellationToken cancellationToken) =>
                {
                    await revoke.ExecuteAsync(key, note, cancellationToken);
                    return Results.NoContent();
                })
            .WithName("RevokeMachineToken")
            .WithSummary("Revoke the machine's token. It takes effect at once and the row stays, so that who took it back and when is still readable. A user's act.")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        return endpoints;
    }
}
