namespace Backup.Infra.Restic;

/// <param name="RcloneConfigFile">Given to restic as RCLONE_CONFIG, so that "rclone:" repositories use it.</param>
/// <param name="MaxRetryReports">
/// How many times restic may report "retrying after" within <see cref="ConnectionRetryWindow"/> before the
/// connection is taken as lost and the run is ended. restic itself retries a lost server for about 15 minutes,
/// with waits that grow to more than a minute, and shows nothing but the same message meanwhile.
/// </param>
public sealed record ResticOptions(string ExecutablePath = "restic", string? RcloneConfigFile = null, int MaxRetryReports = 5)
{
    public static readonly TimeSpan ConnectionRetryWindow = TimeSpan.FromMinutes(10);
}
