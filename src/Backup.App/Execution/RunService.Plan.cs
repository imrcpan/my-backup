using Backup.App.Planning;
using Backup.Core;
using Backup.Core.Runs;
using Backup.Infra;
using Backup.Infra.Logging;
using Backup.Infra.Rclone;
using Backup.Infra.Restic;

namespace Backup.App.Execution;

public sealed partial class RunService
{
    /// <summary>How often a plan that is being made is shown again; a plan with a million files would otherwise be copied that often.</summary>
    private static readonly TimeSpan PublishInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Makes a plan in the background and returns at once with the run, which is in the state "planning" and shows what is
    /// found as it is found. The plan does not depend on the caller staying: it ends when it is made, when it is stopped
    /// with <see cref="Cancel"/>, or when it fails, and then the run is "planned" or "discarded".
    /// </summary>
    /// <param name="make">Makes the plan; it hands the run to the sink as soon as it exists.</param>
    /// <exception cref="DomainException">The plan was refused before a run existed (a group that is not there, a bad choice).</exception>
    public async Task<Run> PlanAsync(Func<IPlanSink, CancellationToken, Task<Run>> make)
    {
        CancellationTokenSource cancel = new();
        TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PlanSink sink = new(this, cancel, done.Task);
        _ = Task.Run(async () =>
        {
            try
            {
                Run finished = await make(sink, cancel.Token);
                sink.Finish(finished);
            }
            catch (OperationCanceledException error) when (cancel.IsCancellationRequested)
            {
                sink.Fail(error, "The plan was stopped.", false);
            }
            catch (Exception error) when (error is DomainException or ExternalToolException)
            {
                // A refusal is known to happen; what it says is enough.
                sink.Fail(error, error.Message, false);
            }
            catch (Exception error)
            {
                // Not an error that is known to happen, so the stack is kept for whoever has to find it.
                sink.Fail(error, error.Message, true);
            }
            finally
            {
                sink.End();
                done.SetResult();
                cancel.Dispose();
            }
        });
        return await sink.Started;
    }

    private Run BeginPlan(Run run, CancellationTokenSource cancel, Task done)
    {
        lock (_gate)
        {
            _planning[run.Id] = (cancel, done);
        }

        runs.Add(run.Clone());
        return runs.Find(run.Id)!;
    }

    private void ShowPlan(string runId, Run copy) => runs.Touch(runId, r =>
    {
        r.State = copy.State;
        r.Steps = copy.Steps;
    });

    /// <summary>The plan is whole: its lists are written to files and the run is kept as it is.</summary>
    private void FinishPlan(Run plan)
    {
        WriteDiffs(plan);
        Run copy = plan.Clone();
        runs.Update(plan.Id, r =>
        {
            r.State = copy.State;
            r.Steps = copy.Steps;

            // A plan is good for a time from when it is ready, not from when it was begun, which may be long before.
            r.CreatedAt = time.GetUtcNow();
        });
        diffs.Keep(runs.Ids());
    }

    private void DiscardPlan(string runId, string groupId, string message, Exception? unexpected)
    {
        SecretRedactor redactor = workspace.Read((devices, groups) => new SecretRedactor(
            (groups.Find(groupId)?.Objects.Select(o => o.Password) ?? []).Concat(devices.Devices.Select(d => d.Password))));
        if (unexpected != null)
        {
            log.Append(runId, $"The plan could not be made: unexpected error: {unexpected}", redactor);
        }

        runs.Update(runId, r =>
        {
            r.State = RunState.Discarded;
            r.FinishedAt = time.GetUtcNow();
            r.ErrorMessage = redactor.Redact(message);
            foreach (RunStep step in r.Steps.Where(s => s.State == StepState.Planning))
            {
                step.State = StepState.Pending;
            }
        });
    }

    private void EndPlan(string runId)
    {
        lock (_gate)
        {
            _planning.Remove(runId);
        }
    }

    private sealed class PlanSink(RunService service, CancellationTokenSource cancel, Task done) : IPlanSink
    {
        private readonly object _gate = new();
        private readonly TaskCompletionSource<Run> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? _runId;
        private string _groupId = "";
        private long _last;

        /// <summary>The run, as soon as it exists; the exception of the plan if it was refused before.</summary>
        public Task<Run> Started => _started.Task;

        public void Publish(Run run, bool force)
        {
            lock (_gate)
            {
                if (_runId == null)
                {
                    _runId = run.Id;
                    _groupId = run.GroupId;
                    _last = Environment.TickCount64;
                    _started.SetResult(service.BeginPlan(run, cancel, done));
                    return;
                }

                long now = Environment.TickCount64;
                if (force || now - _last >= PublishInterval.TotalMilliseconds)
                {
                    _last = now;
                    service.ShowPlan(_runId, run.Clone());
                }
            }
        }

        public void Finish(Run plan)
        {
            lock (_gate)
            {
                service.FinishPlan(plan);
            }
        }

        public void Fail(Exception error, string message, bool unexpected)
        {
            lock (_gate)
            {
                if (_runId == null)
                {
                    // No run exists yet, so whoever asked for the plan is told what went wrong.
                    _started.TrySetException(error);
                }
                else
                {
                    service.DiscardPlan(_runId, _groupId, message, unexpected ? error : null);
                }
            }
        }

        public void End()
        {
            lock (_gate)
            {
                if (_runId != null)
                {
                    service.EndPlan(_runId);
                }
            }
        }
    }
}
