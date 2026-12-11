using Backup.App.Execution;
using Backup.App.Planning;
using Backup.Core;
using Backup.Core.Runs;
using Backup.Infra.Logging;
using Backup.Infra.Persistence;

namespace Backup.Server.Api;

public sealed record SyncRunRequest(string? GroupId, string? SourceObjectId, string[]? TargetObjectIds);

public sealed record RestoreRunRequest(string? GroupId, string? ObjectId, string? SnapshotId, string? TargetDirectory, string[]? Paths);

public sealed record ForgetRunRequest(string? GroupId, string? ObjectId, string[]? SnapshotIds, bool Prune);

public sealed record ObjectRunRequest(string? GroupId, string? ObjectId);

public sealed record CheckRunRequest(string? GroupId, string? ObjectId, CheckDepth Depth, int? SubsetPercent);

public sealed record StartRequest(bool AcknowledgeDestructive);

public sealed record RunLogDto(string[] Lines);

public static class RunEndpoints
{
    public static void Map(WebApplication app)
    {
        RouteGroupBuilder api = app.MapGroup("/api/runs");

        // Planning only reads and tries. It goes on in the background and the answer is the run, which shows what is found as it
        // is found; when the plan is whole it waits for the user to start it.
        api.MapPost("/sync", async (SyncRunRequest request, RunPlanner planner, RunService service) =>
            await service.PlanAsync((sink, cancellationToken) => planner.PlanSyncAsync(request.GroupId ?? "", request.SourceObjectId, request.TargetObjectIds, cancellationToken, sink)));

        api.MapPost("/sync/direct", (SyncRunRequest request, RunService service) =>
            service.StartDirectSync(request.GroupId ?? "", request.SourceObjectId, request.TargetObjectIds));

        api.MapPost("/restore", async (RestoreRunRequest request, RunPlanner planner, RunService service) =>
            await service.PlanAsync((sink, cancellationToken) => planner.PlanRestoreAsync(request.GroupId ?? "", request.ObjectId ?? "", request.SnapshotId, request.TargetDirectory, request.Paths, cancellationToken, sink)));

        api.MapPost("/forget", async (ForgetRunRequest request, RunPlanner planner, RunService service) =>
            await service.PlanAsync((sink, cancellationToken) => planner.PlanForgetAsync(request.GroupId ?? "", request.ObjectId ?? "", request.SnapshotIds, request.Prune, cancellationToken, sink)));

        api.MapPost("/prune", async (ObjectRunRequest request, RunPlanner planner, RunService service) =>
            await service.PlanAsync((sink, cancellationToken) => planner.PlanPruneAsync(request.GroupId ?? "", request.ObjectId ?? "", cancellationToken, sink)));

        api.MapPost("/check", async (CheckRunRequest request, RunPlanner planner, RunService service) =>
            await service.PlanAsync((sink, cancellationToken) => planner.PlanCheckAsync(request.GroupId ?? "", request.ObjectId ?? "", request.Depth, request.SubsetPercent ?? 10, cancellationToken, sink)));

        api.MapGet("/", (RunCatalog runs) => runs.List());

        api.MapGet("/{id}", (string id, RunCatalog runs) =>
            runs.Find(id) ?? throw new DomainException("run_not_found", "The run does not exist."));

        api.MapGet("/{id}/log", (string id, int? lines, RunCatalog runs, IRunLog log) =>
        {
            if (runs.Find(id) == null)
            {
                throw new DomainException("run_not_found", "The run does not exist.");
            }

            return new RunLogDto([.. log.Tail(id, Math.Clamp(lines ?? 500, 1, 5000))]);
        });

        // The whole list of what a step does, as a text file to save. The plan on the screen shows only the start of it.
        api.MapGet("/{id}/steps/{stepId}/diff", (string id, string stepId, RunCatalog runs, IPlanDiffStore diffs) =>
        {
            Run run = runs.Find(id) ?? throw new DomainException("run_not_found", "The run does not exist.");
            RunStep step = run.Steps.Find(s => s.Id == stepId) ?? throw new DomainException("step_not_found", "The step does not exist.");
            Stream stream = (step.HasDiff ? diffs.Open(run.Id, step.Id) : null)
                ?? throw new DomainException("diff_not_found", "This step has no complete diff.");
            return Results.Stream(stream, "text/plain; charset=utf-8", $"my_backup_diff_{run.Id}_{step.Kind}.txt");
        });

        api.MapPost("/{id}/start", (string id, StartRequest request, RunService service) => service.Start(id, request.AcknowledgeDestructive));

        api.MapPost("/{id}/cancel", async (string id, RunService service, RunCatalog runs) =>
        {
            service.Cancel(id);

            // A plan stops at once; the answer shows it as discarded. A run that is going is not waited for.
            await service.WaitForPlanAsync(id);
            return runs.Find(id);
        });

        api.MapPost("/{id}/discard", (string id, RunService service, RunCatalog runs) =>
        {
            service.Discard(id);
            return runs.Find(id);
        });
    }
}
