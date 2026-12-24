using App.Modules.Timings.Data;
using App.StartUp.Database;
using CSharp_Result;
using Domain.Schedule;
using Domain.Timings;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Schedules.Data;

// A row exists only while KTMB's list does not show the train; see MissingTrain
[PrimaryKey(nameof(Date), nameof(Direction), nameof(Time))]
public class MissingTrainData
{
  public DateOnly Date { get; set; }

  public int Direction { get; set; }

  public TimeOnly Time { get; set; }

  public DateTime Since { get; set; }

  public DateTime LastReadAt { get; set; }

  public DateTime LastCountedAt { get; set; }

  public int Reads { get; set; }

  public bool Suspicious { get; set; }
}

public class MissingTrainRepository(MainDbContext db, ILogger<MissingTrainRepository> logger)
  : IMissingTrainRepository
{
  public Task<Result<MissingTrain[]>> List() => this.Read(db.MissingTrains);

  public Task<Result<MissingTrain[]>> Of(DateOnly date, TrainDirection direction)
  {
    var d = direction.ToData();
    return this.Read(db.MissingTrains.Where(x => x.Date == date && x.Direction == d));
  }

  public async Task<Result<Unit>> Replace(DateOnly date, TrainDirection direction, MissingTrain[] trains)
  {
    try
    {
      var d = direction.ToData();
      await db.MissingTrains.Where(x => x.Date == date && x.Direction == d).ExecuteDeleteAsync();
      var rows = trains
        .Select(t => new MissingTrainData
        {
          Date = date,
          Direction = d,
          Time = t.Time,
          Since = t.Since,
          LastReadAt = t.LastReadAt,
          LastCountedAt = t.LastCountedAt,
          Reads = t.Reads,
          Suspicious = t.Suspicious,
        })
        .ToArray();
      db.MissingTrains.AddRange(rows);
      await db.SaveChangesAsync();
      foreach (var row in rows)
        db.Entry(row).State = EntityState.Detached;
      return new Unit();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to store missing trains on {Date} {Direction}", date, direction);
      return e;
    }
  }

  public async Task<Result<Unit>> DeleteBefore(DateOnly date)
  {
    try
    {
      await db.MissingTrains.Where(x => x.Date < date).ExecuteDeleteAsync();
      return new Unit();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to delete missing trains before {Date}", date);
      return e;
    }
  }

  private async Task<Result<MissingTrain[]>> Read(IQueryable<MissingTrainData> query)
  {
    try
    {
      var rows = await query.AsNoTracking().ToArrayAsync();
      return rows
        .Select(x => new MissingTrain
        {
          Date = x.Date,
          Direction = x.Direction.ToTrainDirection(),
          Time = x.Time,
          Since = x.Since,
          LastReadAt = x.LastReadAt,
          LastCountedAt = x.LastCountedAt,
          Reads = x.Reads,
          Suspicious = x.Suspicious,
        })
        .ToArray();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to read missing trains");
      return e;
    }
  }
}
