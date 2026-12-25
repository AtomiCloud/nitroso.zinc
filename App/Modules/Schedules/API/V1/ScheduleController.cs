using System.Net.Mime;
using App.Error.V1;
using App.Modules.Common;
using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using App.Utility;
using Asp.Versioning;
using CSharp_Result;
using Domain.Schedule;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace App.Modules.Schedules.API.V1;

[ApiVersion(1.0)]
[ApiController]
[Consumes(MediaTypeNames.Application.Json)]
[Route("api/v{version:apiVersion}/[controller]")]
public class ScheduleController(
  IScheduleService service,
  ScheduleRecordReqValidator scheduleRecordReqValidator,
  ScheduleBulkUpdateReqValidator schedulePrincipalReqValidator,
  ScheduleRangeReqValidator scheduleRangeReqValidator,
  ScheduleDateReqValidator scheduleDateReqValidator,
  IAuthHelper authHelper
) : AtomiControllerBase(authHelper)
{
  [Authorize(Policy = AuthPolicies.AdminOrTin), HttpGet("latest")]
  public async Task<ActionResult<LatestScheduleRes>> Latest()
  {
    var result = await service.Latest().Then(x => x?.ToRes(), Errors.MapAll);
    return this.ReturnNullableResult(
      result,
      new EntityNotFound("There has been no schedules", typeof(Schedule), "latest")
    );
  }

  [HttpGet("range/{From}/{To}")]
  public async Task<ActionResult<IEnumerable<SchedulePrincipalRes>>> Range(
    [FromRoute] ScheduleRangeReq req
  )
  {
    var result = await scheduleRangeReqValidator
      .ValidateAsyncResult(req, "Invalid ScheduleRangeReq")
      .ThenAwait(x => service.Range(x.From.ToDate(), x.To.ToDate()))
      .Then(x => x.Select(x => x.ToRes()), Errors.MapAll);
    return this.ReturnResult(result);
  }

  [HttpGet("{Date}")]
  public async Task<ActionResult<SchedulePrincipalRes>> Get(
    [FromRoute] ScheduleDateReq req,
    [FromServices] WeekdaySalesGuard weekdaySales
  )
  {
    var result = await scheduleDateReqValidator
      .ValidateAsyncResult(req, "Invalid ScheduleGetReq")
      .ThenAwait(x => service.Get(x.Date.ToDate()))
      .ThenAwait(async x => (Result<SchedulePrincipalRes>)await weekdaySales.Mark(x.Principal));
    return this.ReturnResult(result);
  }

  [Authorize(Policy = AuthPolicies.AdminOrTin), HttpPut("{Date}")]
  public async Task<ActionResult<SchedulePrincipalRes>> Update(
    [FromRoute] ScheduleDateReq dateReq,
    [FromBody] ScheduleRecordReq record
  )
  {
    var result = await scheduleDateReqValidator
      .ValidateAsyncResult(dateReq, "Invalid ScheduleGetReq")
      .ThenAwait(_ =>
        scheduleRecordReqValidator.ValidateAsyncResult(record, "Invalid ScheduleRecordReq")
      )
      .ThenAwait(_ => service.Update(dateReq.Date.ToDate(), record.ToDomain()))
      .Then(x => x.ToRes(), Errors.MapAll);
    return this.ReturnResult(result);
  }

  [Authorize(Policy = AuthPolicies.AdminOrTin), HttpPut("bulk")]
  public async Task<ActionResult> BulkUpdate([FromBody] ScheduleBulkUpdateReq schedules)
  {
    var result = await schedulePrincipalReqValidator
      .ValidateAsyncResult(schedules, "ScheduleBulkUpdateReqValidator")
      .ThenAwait(x => service.BulkUpdate(x.ToDomain()));
    return this.ReturnUnitResult(result);
  }

  // what KTMB lists for dates it has opened; the evidence for a train that does not run
  [Authorize(Policy = AuthPolicies.AdminOrTin), HttpPut("readings")]
  public async Task<ActionResult> Readings(
    [FromBody] TrainReadingsReq readings,
    [FromServices] TrainReadingsReqValidator readingsValidator,
    [FromServices] ITrainReadingService readingService
  )
  {
    var result = await readingsValidator
      .ValidateAsyncResult(readings, "Invalid TrainReadingsReq")
      .ThenAwait(x => readingService.Record(x.ToDomain()));
    return this.ReturnUnitResult(result);
  }

  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpDelete("{Date}")]
  public async Task<ActionResult> Delete([FromRoute] ScheduleDateReq req)
  {
    var result = await scheduleDateReqValidator
      .ValidateAsyncResult(req, "Invalid ScheduleGetReq")
      .ThenAwait(x => service.Delete(x.Date.ToDate()));
    return this.ReturnUnitNullableResult(
      result,
      new EntityNotFound("Schedule Not Found", typeof(Schedule), req.Date)
    );
  }
}
