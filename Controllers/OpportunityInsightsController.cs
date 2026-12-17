using AllenKerberAutoSupply.Models;
using AllenKerberAutoSupply.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AllenKerberAutoSupply.Controllers;

[ApiController]
[Route("api/opportunities")]
[Authorize(Policy = AuthorizationPolicies.ActiveAccount, Roles = RoleNames.SalesAdmin)]
public sealed class OpportunityInsightsController(
    IOpportunityExportJobOrchestrator orchestrator,
    IRetentionTrainingJobOrchestrator trainingOrchestrator,
    IRetentionTrainingFeedbackStore feedbackStore) : ControllerBase
{
    [HttpPost("exports")]
    public async Task<ActionResult<OpportunityExportAccepted>> StartExport(CancellationToken cancellationToken)
    {
        var accepted = await orchestrator.StartExportAsync(cancellationToken);
        return Accepted(accepted);
    }

    [HttpGet("exports/status")]
    public async Task<ActionResult<OpportunityExportStatus>> GetExportStatus(
        [FromQuery] string operationName,
        CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await orchestrator.GetStatusAsync(operationName, cancellationToken));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpPost("trainings")]
    public async Task<ActionResult<RetentionTrainingAccepted>> StartRetentionTraining(
        CancellationToken cancellationToken)
    {
        var accepted = await trainingOrchestrator.StartTrainingAsync(cancellationToken);
        return Accepted(accepted);
    }

    [HttpPost("feedback/not-risky")]
    public async Task<IActionResult> RecordNotRiskyFeedback(
        [FromBody] NotRiskyFeedbackRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            await feedbackStore.RecordNotRiskyAsync(
                request.CustomerNumber,
                request.ScoringSnapshotTime,
                cancellationToken);
            return NoContent();
        }
        catch (KeyNotFoundException ex)
        {
            return Conflict(new { message = ex.Message });
        }
        catch (ArgumentOutOfRangeException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpGet("trainings/status")]
    public async Task<ActionResult<RetentionTrainingStatus>> GetRetentionTrainingStatus(
        [FromQuery] string jobName,
        CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await trainingOrchestrator.GetTrainingStatusAsync(jobName, cancellationToken));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }
}
