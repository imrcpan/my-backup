using Backup.Core.Runs;

namespace Backup.App.Planning;

/// <summary>Where the planner shows how far it is, so that the plan can be read while it is still being made.</summary>
public interface IPlanSink
{
    /// <summary>
    /// Hands over the plan as it stands; the first call tells that the run exists. The planner goes on changing its
    /// run, so the sink must copy what it needs before it returns.
    /// </summary>
    /// <param name="force">Say it even if the sink was told a moment ago; false for the many small changes.</param>
    void Publish(Run run, bool force);
}
