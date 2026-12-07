using Backup.Core;
using Backup.Core.Runs;
using Xunit;

namespace Backup.App.Tests;

/// <summary>A plan is made in the background: it can be read while it is made, stopped, and it ends as planned or discarded.</summary>
public sealed class PlanInBackgroundTests : IDisposable
{
    private readonly FakeRestic _restic = new();
    private readonly RunServiceFixture _fx;
    private readonly StorageObject _source;
    private readonly StorageObject _repo;

    public PlanInBackgroundTests()
    {
        _fx = new RunServiceFixture(_restic);
        string docs = Directory.CreateDirectory(Path.Combine(_fx.Planner.Root, "docs")).FullName;
        File.WriteAllText(Path.Combine(docs, "a.txt"), "hello");
        _source = _fx.Planner.Add("local", docs, false);
        _repo = _fx.Planner.Add("local", Path.Combine(_fx.Planner.Root, "repo"), true);
    }

    public void Dispose() => _fx.Dispose();

    private Task<Run> Plan() =>
        _fx.Service.PlanAsync((sink, ct) => _fx.PlanMaker.PlanSyncAsync(_fx.Planner.GroupId, _source.Id, [_repo.Id], ct, sink));

    [Fact]
    public async Task What_the_tool_has_found_is_shown_before_the_step_is_done()
    {
        TaskCompletionSource inside = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _restic.OnPlanBackup = async ct =>
        {
            inside.SetResult();
            await release.Task.WaitAsync(ct);
        };

        Run started = await Plan();
        await inside.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        RunStep step = Assert.Single(_fx.Runs.Find(started.Id)!.Steps);
        Assert.Equal(StepState.Planning, step.State);
        Assert.Equal(2, step.ToAdd);
        Assert.Equal(12, step.Bytes);
        Assert.Equal(["a.txt", "b.txt"], step.Lines.Select(l => Path.GetFileName(l.Path)));

        release.SetResult();
        await _fx.Service.WaitForPlanAsync(started.Id);

        // The final list replaces the live one; the file is not shown twice.
        RunStep done = Assert.Single(_fx.Runs.Find(started.Id)!.Steps);
        Assert.Equal(1, done.ToAdd);
        Assert.Single(done.Lines);
    }

    [Fact]
    public async Task The_run_is_returned_while_planning_with_its_steps_and_is_planned_when_the_plan_is_made()
    {
        TaskCompletionSource inside = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _restic.OnPlanBackup = async ct =>
        {
            inside.SetResult();
            await release.Task.WaitAsync(ct);
        };

        Run started = await Plan();
        await inside.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(RunState.Planning, started.State);
        Run during = _fx.Runs.Find(started.Id)!;
        Assert.Equal(RunState.Planning, during.State);
        Assert.Equal(StepState.Planning, Assert.Single(during.Steps).State);

        release.SetResult();
        await _fx.Service.WaitForPlanAsync(started.Id);
        Run made = _fx.Runs.Find(started.Id)!;
        Assert.Equal(RunState.Planned, made.State);
        RunStep step = Assert.Single(made.Steps);
        Assert.Equal(StepState.Pending, step.State);
        Assert.Equal(1, step.ToAdd);

        // It is a plan like any other: it can be started.
        Run run = await _fx.RunToEnd(made);
        Assert.NotEqual(RunState.Planned, run.State);
    }

    [Fact]
    public async Task A_plan_that_is_stopped_is_discarded_and_leaves_nothing_to_start()
    {
        TaskCompletionSource inside = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _restic.OnPlanBackup = async ct =>
        {
            inside.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
        };

        Run started = await Plan();
        await inside.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        _fx.Service.Cancel(started.Id);
        await _fx.Service.WaitForPlanAsync(started.Id);

        Run stopped = _fx.Runs.Find(started.Id)!;
        Assert.Equal(RunState.Discarded, stopped.State);
        Assert.NotNull(stopped.FinishedAt);
        Assert.Equal("The plan was stopped.", stopped.ErrorMessage);
        Assert.DoesNotContain(stopped.Steps, s => s.State == StepState.Planning);
        Assert.Equal("run_not_planned", Assert.Throws<DomainException>(() => _fx.Service.Start(started.Id, true)).Code);
        Assert.Equal("run_not_running", Assert.Throws<DomainException>(() => _fx.Service.Cancel(started.Id)).Code);
    }

    [Fact]
    public async Task A_plan_that_is_refused_before_it_begins_is_an_error_for_the_caller_and_no_run_is_kept()
    {
        DomainException refused = await Assert.ThrowsAsync<DomainException>(() =>
            _fx.Service.PlanAsync((sink, ct) => _fx.PlanMaker.PlanSyncAsync("no-such-group", _source.Id, null, ct, sink)));
        Assert.Equal("group_not_found", refused.Code);
        Assert.Empty(_fx.Runs.List());
    }

    [Fact]
    public async Task A_plan_that_fails_unexpectedly_is_discarded_with_the_reason_and_the_stack_is_logged()
    {
        _restic.OnPlanBackup = _ => throw new InvalidOperationException("disk exploded");

        Run started = await Plan();
        await _fx.Service.WaitForPlanAsync(started.Id);

        Run failed = _fx.Runs.Find(started.Id)!;
        Assert.Equal(RunState.Discarded, failed.State);
        Assert.Equal("disk exploded", failed.ErrorMessage);
        string log = string.Join('\n', _fx.Log.Tail(started.Id, 50));
        Assert.Contains("unexpected error", log);
        Assert.Contains("InvalidOperationException", log);
    }

    [Fact]
    public async Task A_plan_is_good_for_its_time_from_when_it_is_ready()
    {
        TaskCompletionSource inside = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _restic.OnPlanBackup = async ct =>
        {
            inside.SetResult();
            await release.Task.WaitAsync(ct);
        };

        Run started = await Plan();
        await inside.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        _fx.Time.Now += TimeSpan.FromMinutes(25);
        release.SetResult();
        await _fx.Service.WaitForPlanAsync(started.Id);

        _fx.Time.Now += TimeSpan.FromMinutes(10);
        Assert.Equal(RunState.Running, _fx.Service.Start(started.Id, true).State);
        await _fx.Service.WaitAsync(started.Id);
    }
}
