using AgroTrade.Api;
using AgroTrade.Application.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AgroTrade.Api.Controllers;

[ApiController]
[Route("api/activity-logs")]
[Authorize(Policy = AuthorizationPolicies.AdminOrManager)]
public class ActivityLogsController(IActivityLogService activityLogService) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(
        [FromQuery] int? take,
        [FromQuery] int? page,
        [FromQuery] DateTimeOffset? from,
        [FromQuery] DateTimeOffset? before,
        CancellationToken cancellationToken)
    {
        if (page is null)
        {
            return Ok(await activityLogService.GetImportantAsync(take ?? 80, cancellationToken));
        }

        var pageSize = Math.Clamp(take ?? 10, 1, 100);
        var offset = ((long)page.Value - 1) * pageSize;
        if (offset is < 0 or > int.MaxValue || (from.HasValue && before.HasValue && from >= before))
        {
            return BadRequest();
        }

        var logs = await activityLogService.GetImportantAsync(
            pageSize + 1, cancellationToken, (int)offset, from?.ToUniversalTime(), before?.ToUniversalTime());
        return Ok(new { items = logs.Take(pageSize), hasMore = logs.Count > pageSize });
    }
}
