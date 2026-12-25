using App.Modules.Users.API.V1;
using Microsoft.AspNetCore.Mvc;

namespace App.Modules.Schedules.API.V1;

// REQ
public record ScheduleRangeReq([FromRoute] string From, [FromRoute] string To);

public record ScheduleDateReq([FromRoute] string Date);

public record ScheduleRecordReq(bool Confirmed, string[] JToWExcluded, string[] WToJExcluded);

public record SchedulePrincipalReq(string Date, ScheduleRecordReq Record);

public record ScheduleBulkUpdateReq(IEnumerable<SchedulePrincipalReq> Schedules);

// what KTMB listed, per date and direction, exactly as read
public record TrainReadingReq(string Date, string Direction, string[] Times);

public record TrainReadingsReq(IEnumerable<TrainReadingReq> Readings);

// RESP
public record LatestScheduleRes(string Date);

public record SchedulePrincipalRes(
  string Date,
  bool Confirmed,
  string[] JToWExcluded,
  string[] WToJExcluded,
  // only for one date KTMB has not opened yet: times it does not run on that weekday, so they are not sold
  string[]? JToWNotSold = null,
  string[]? WToJNotSold = null
);
