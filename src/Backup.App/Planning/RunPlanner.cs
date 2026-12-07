using Backup.Core;
using Backup.Core.Runs;
using Backup.Infra;
using Backup.Infra.Rclone;
using Backup.Infra.Restic;
using Backup.Infra.Storage;

namespace Backup.App.Planning;

/// <summary>
/// Makes the plans that the user confirms before anything is changed. A plan is made by reading
/// and by dry runs only; a step that cannot be done is marked blocked with the reason.
/// </summary>
public sealed partial class RunPlanner(
    Workspace workspace,
    IDeviceResolver resolver,
    IResticClient restic,
    IRcloneClient rclone,
    TimeProvider time)
{
    public const int MaxLines = 500;

    /// <summary>The group and the devices as they are now, copied so that the plan does not depend on later changes.</summary>
    private sealed record Snapshot(BackupGroup Group, IReadOnlyDictionary<string, StorageDevice> Devices);

    private Snapshot Take(string groupId) => workspace.Read((devices, groups) =>
    {
        BackupGroup group = groups.Get(groupId);
        return new Snapshot(
            new BackupGroup { Id = group.Id, Name = group.Name, Objects = [.. group.Objects] },
            devices.Devices.ToDictionary(d => d.Id));
    });

    private static StorageObject FindObject(Snapshot snapshot, string? objectId) =>
        snapshot.Group.Objects.Find(o => o.Id == objectId)
            ?? throw new DomainException("object_not_found", "The storage object does not exist.");

    private ResolvedLocation Resolve(Snapshot snapshot, StorageObject item, bool forWrite)
    {
        StorageDevice device = snapshot.Devices.GetValueOrDefault(item.DeviceId)
            ?? throw new DomainException("device_not_found", "The storage device does not exist.");
        return resolver.Resolve(item, device, forWrite);
    }

    private async Task EnsureReadyAsync(ResolvedLocation location, CancellationToken cancellationToken)
    {
        if (location.RcloneRemote == null)
        {
            return;
        }

        RemoteStatus status = await rclone.CheckRemoteAsync(location.RcloneRemote, cancellationToken);
        if (status.State != RemoteState.Ready)
        {
            throw new DomainException(
                status.State == RemoteState.NotConfigured ? "remote_not_configured" : "remote_unreachable",
                status.Message ?? $"The remote '{location.RcloneRemote}' is not ready.");
        }
    }

    private static ResticRepository Repository(ResolvedLocation location) => new(location.ResticLocation, location.Object.Password!);

    private Run NewRun(RunKind kind, Snapshot snapshot, string sourceObjectId, IEnumerable<StorageObject> involved) => new()
    {
        Id = "r" + Guid.NewGuid().ToString("N")[..12],
        Kind = kind,
        GroupId = snapshot.Group.Id,
        GroupName = snapshot.Group.Name,
        SourceObjectId = sourceObjectId,
        Fingerprint = Fingerprint.Of(involved, snapshot.Devices),
        State = RunState.Planning,
        CreatedAt = time.GetUtcNow(),
    };

    private static RunStep NewStep(StepKind kind, string targetObjectId) => new()
    {
        Id = "s" + Guid.NewGuid().ToString("N")[..8],
        Kind = kind,
        TargetObjectId = targetObjectId,
        State = StepState.Pending,
    };

    /// <summary>
    /// Makes the plan of one step; a refusal or a tool error does not stop the plan, it blocks that step. The sink is told
    /// when the step starts and when it ends.
    /// </summary>
    private static async Task PlanStepAsync(Run run, RunStep step, Func<RunStep, Task> plan, IPlanSink? sink)
    {
        step.State = StepState.Planning;
        sink?.Publish(run, true);
        try
        {
            await plan(step);
        }
        catch (DomainException error)
        {
            Block(step, error.Code, error.Message);
        }
        catch (ExternalToolException error)
        {
            Block(step, error.Code, error.Message);
        }

        if (step.State == StepState.Planning)
        {
            step.State = StepState.Pending;
        }

        sink?.Publish(run, true);
    }

    /// <summary>The plan of a run with one step, which is made now.</summary>
    private static async Task<Run> PlanOneAsync(Run run, StepKind kind, string targetObjectId, Func<RunStep, Task> plan, IPlanSink? sink)
    {
        RunStep step = NewStep(kind, targetObjectId);
        run.Steps.Add(step);
        sink?.Publish(run, true);
        await PlanStepAsync(run, step, plan, sink);
        return Ready(run, sink);
    }

    private static Run Ready(Run run, IPlanSink? sink)
    {
        run.State = RunState.Planned;
        sink?.Publish(run, true);
        return run;
    }

    private static void Block(RunStep step, string code, string message)
    {
        step.State = StepState.Blocked;
        step.ErrorCode = code;
        step.ErrorMessage = message;
    }

    /// <summary>
    /// Shows what a tool finds while it is still looking: the counts and the first lines of the step, in the order
    /// the tool says them. The sorted result replaces them when the tool is done.
    /// </summary>
    private sealed class LiveLines(Run run, RunStep step, IPlanSink? sink)
    {
        public void Add(string action, string path, long size)
        {
            switch (action)
            {
                case "new" or "copy":
                    step.ToAdd++;
                    step.Bytes += size;
                    break;
                case "modified":
                    step.ToChange++;
                    step.Bytes += size;
                    break;
                case "delete":
                    step.ToDelete++;
                    step.BytesToDelete += size;
                    break;
            }

            if (step.Lines.Count < MaxLines)
            {
                step.Lines.Add(new PlanLine { Action = action, Path = path, Size = size });
            }
            else
            {
                step.LinesTruncated = true;
            }

            sink?.Publish(run, false);
        }
    }

    /// <summary>Puts the final lines in place of the ones that were shown live.</summary>
    private static void AddLines(RunStep step, IEnumerable<PlanLine> lines, bool truncated)
    {
        step.Lines.Clear();
        step.Lines.AddRange(lines);
        step.LinesTruncated = truncated;
    }

    /// <summary>Hands over the whole list; the service that registers the plan writes it to a file for the user to download.</summary>
    private static void KeepWholeDiff(RunStep step, IEnumerable<PlanLine> all) => step.CompleteDiff = [.. all];

    private static bool Inside(string path, string parent)
    {
        string p = Path.GetFullPath(path).TrimEnd('/') + "/";
        string d = Path.GetFullPath(parent).TrimEnd('/') + "/";
        return p.StartsWith(d, StringComparison.Ordinal);
    }
}
