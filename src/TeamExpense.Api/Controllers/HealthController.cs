using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TeamExpense.Api.Data;

namespace TeamExpense.Api.Controllers;

[ApiController]
[Route("health")]
[AllowAnonymous]
public sealed class HealthController : ControllerBase
{
    private readonly IDbContextFactory<MasterDbContext> _masterDbFactory;

    public HealthController(IDbContextFactory<MasterDbContext> masterDbFactory)
    {
        _masterDbFactory = masterDbFactory;
    }

    [HttpGet]
    [EndpointSummary("Health check")]
    [EndpointDescription("Verifies Master SQLite database connectivity without requiring authentication.")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> GetAsync(CancellationToken cancellationToken)
    {
        await using var db = await _masterDbFactory.CreateDbContextAsync(cancellationToken);
        var canConnect = await db.Database.CanConnectAsync(cancellationToken);

        if (!canConnect)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                status = "Unhealthy",
                database = "Disconnected"
            });
        }

        return Ok(new
        {
            status = "Healthy",
            database = "Connected"
        });
    }
}
