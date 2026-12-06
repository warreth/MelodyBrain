using MelodyBrain.Api.Automation;
using MelodyBrain.Api.Configuration;
using Microsoft.AspNetCore.Mvc;

namespace MelodyBrain.Api.Controllers;

[ApiController]
[Route("api/automation")]
[Route("api/v1/automation")]
[Produces("application/json")]
public sealed class AutomationController : ControllerBase
{
    private readonly AutomationService _automation;

    public AutomationController(AutomationService automation)
    {
        _automation = automation;
    }

    [HttpGet]
    [ProducesResponseType(typeof(AutomationResponse), StatusCodes.Status200OK)]
    public ActionResult<AutomationResponse> Get() => Ok(_automation.GetStatus());

    [HttpPut]
    [ProducesResponseType(typeof(AutomationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<AutomationResponse> Put([FromBody] AutomationConfig? config)
    {
        if (config is null)
        {
            return BadRequest(new { message = "Automation settings are required." });
        }
        try
        {
            return Ok(_automation.SaveConfig(config));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    [HttpPost("{task}/run")]
    [ProducesResponseType(typeof(AutomationRunState), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<AutomationRunState>> Run(
        string task,
        CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _automation.RunNowAsync(task, cancellationToken));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
        catch (AutomationBusyException exception)
        {
            return Conflict(new { message = exception.Message });
        }
    }
}
