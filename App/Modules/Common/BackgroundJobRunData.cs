using System.ComponentModel.DataAnnotations;

namespace App.Modules.Common;

// One row per background job: when its last run STARTED (database clock).
// Shared by every pod, so a job runs about once per interval across the whole
// fleet rather than once per pod per interval (see SingleRunnerJob).
public class BackgroundJobRunData
{
  [Key, MaxLength(64)]
  public string JobKey { get; set; } = string.Empty;

  public DateTime LastStartedAt { get; set; }
}
